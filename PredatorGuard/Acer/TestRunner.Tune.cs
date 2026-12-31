using PredatorGuard.Hardware;
using PredatorGuard.Shared;
using PredatorGuard.Tools;

namespace PredatorGuard.Acer;

/// <summary>
/// Автоподстройка под реальное охлаждение, для текущего режима и текущих настроек вентиляторов:
///  1) эталон: несколько секунд на заводской мощности, пока радиатор холодный, — скорость этого же процессора без перегрева;
///  2) под постоянной нагрузкой мощность меняется, пока температура не установится около цели;
///  3) одним потоком подбирается потолок частоты: он отвечает за скачки температуры в простое.
/// </summary>
internal sealed partial class TestRunner
{
    private const int TargetTemp = 90;        // запас до троттлинга и на жаркую погоду
    private const int StepSeconds = 8;        // столько же, сколько окно PL1
    private const int MinTuneSeconds = 150;   // радиатор прогревается минуты: раньше результат был бы завышен
    private const int MaxTuneSeconds = 320;
    private const int FactoryPl2 = 157;

    private void RunTune(CancellationToken token)
    {
        ThermalProfile mode = _gaming.GetProfile();
        if (ModePlan.FirmwarePl1Watts(mode) is not { } factory || ModePlan.FirmwareMinWatts(mode) is not { } minimum)
            throw new InvalidOperationException($"Для режима «{ProfileNames.Title(mode.ToString())}» неизвестны заводские лимиты.");

        var limits = new PackageLimits(_msr);
        if (!_profiles.LimitsAdjustable)
            throw new InvalidOperationException("Лимиты заблокированы до перезагрузки. Выполните от администратора " +
                "«PredatorGuard.exe --install -p performance --no-lock», перезагрузитесь и повторите.");

        var meter = new CpuMeter(_msr);
        Write($"Автоподстройка. Режим {mode}, заводская мощность {factory} Вт, цель {TargetTemp} °C.");
        Measure(meter, mode, "Остывание", 15, 0, 4, token);

        double referenceSpeed, speed = 0;
        int watts, temp = 0, fan = 0;
        bool referenceHot;

        using (var burner = new CpuBurner())
        {
            // 1. Эталон
            SetLimit(limits, factory);
            Measure(meter, mode, "Эталон: разгон", 3, 4, 5, token);
            var (reference, referenceRate) = MeasureSpeed(burner, meter, mode, "Эталон", 6, 5, 7, token);
            referenceSpeed = referenceRate;
            referenceHot = reference.Exists(r => r.Cpu.Thermal);
            double referenceWatts = reference.Average(r => r.Cpu.Watts);
            if (!referenceHot && IsClamped(mode, referenceWatts, factory))
                throw new InvalidOperationException($"Прошивка держит процессор на минимуме ({referenceWatts:F0} Вт вместо {factory}): " +
                    "подстраивать нечего. Пришлите журнал PredatorGuard.log.");
            Write($"Эталон: {referenceWatts:F0} Вт, скорость {referenceSpeed:F0}{(referenceHot ? ", уже с троттлингом" : "")}.");

            // 2. Мощность
            watts = (int)(factory * 0.8);
            int stable = 0, elapsed = 0;
            double previous = 0;
            while (true)
            {
                SetLimit(limits, watts);
                int progress = 7 + 75 * elapsed / MaxTuneSeconds;
                var (rows, rate) = MeasureSpeed(burner, meter, mode, $"Подбор: {watts} Вт", StepSeconds, progress, progress + 2, token);
                elapsed += StepSeconds;
                speed = rate;
                double average = rows.TakeLast(5).Average(r => r.Cpu.PackageTemp);
                temp = (int)Math.Round(average);
                fan = rows[^1].CpuFan ?? 0;

                double error = TargetTemp - average;
                bool atFactory = watts == factory && error >= 0 && average - previous <= 0.5;   // держит заводскую, и температура уже не растёт
                bool atMinimum = watts == minimum && error <= 0;
                stable = Math.Abs(error) <= 1.5 || atFactory || atMinimum ? stable + 1 : 0;
                previous = average;
                if (elapsed >= MinTuneSeconds && stable >= 4 || elapsed >= MaxTuneSeconds)
                    break;

                // вверх осторожнее, чем вниз: температура отстаёт от мощности
                if (Math.Abs(error) > 1.5)
                    watts = Math.Clamp((int)Math.Round(watts + Math.Clamp(error * 0.8, -8, 4)), minimum, factory);
            }
        }

        if (temp > TargetTemp + 2)   // не успело установиться — лучше чуть ниже
            watts = Math.Max(minimum, watts - 3);

        // 3. Частота одного ядра
        int maxMhz = TuneFrequency(meter, mode, token);

        int pl2 = Math.Min(FactoryPl2, (int)Math.Round(watts * 1.2));
        double percent = referenceSpeed > 0 ? Math.Min(100, 100 * speed / referenceSpeed) : 0;
        bool factoryHeld = watts == factory;

        var settings = _store.Current;
        var cfg = settings.GetProfile(mode.ToString());
        cfg.CpuPl1Watts = factoryHeld ? null : watts;
        cfg.CpuPl2Watts = factoryHeld ? null : pl2;
        cfg.CpuMaxMhz = maxMhz;
        cfg.Tune = new TuneResult
        {
            When = DateTime.Now.ToString("dd.MM.yyyy HH:mm"),
            Watts = watts,
            FactoryWatts = factory,
            Temp = temp,
            FanRpm = fan,
            MaxMhz = maxMhz,
            SpeedPercent = Math.Round(percent, 1),
        };
        _store.Replace(settings);

        var findings = new List<TestFinding>
        {
            factoryHeld
                ? Ok($"Охлаждение держит заводские {factory} Вт: {temp} °C.")
                : watts > minimum
                    ? Info($"Подобрано {watts} Вт (кратковременно {pl2}) вместо заводских {factory}: {temp} °C при {fan} об/мин.")
                    : Bad($"Охлаждение не держит даже минимум режима, {minimum} Вт: {temp} °C. Его нужно обслужить."),
            maxMhz == 0
                ? Ok("Частота одного ядра не ограничена: перегрева нет.")
                : Info($"Потолок частоты {maxMhz} МГц: выше одно ядро греется сильнее {TargetTemp} °C."),
            Info($"Скорость под полной нагрузкой: {percent:F0} % от заводской{(referenceHot ? " (эталон занижен: он уже мерился с троттлингом)" : "")}."),
        };
        if (!factoryHeld && fan is > 0 and < FastFanRpm)
            findings.Add(Info($"Вентиляторы крутились только на {fan} об/мин. С «Кривой» или «Максимумом» результат может быть выше: включите и повторите."));
        Publish(findings, "Настройки подобраны и применены", "Настройки подобраны и применены", "Нужно обслужить охлаждение");
    }

    /// <summary>Замер вместе со скоростью вычислений (порций в секунду).</summary>
    private (List<Row> Rows, double Speed) MeasureSpeed(CpuBurner burner, CpuMeter meter, ThermalProfile mode, string stage,
        int seconds, int fromPercent, int toPercent, CancellationToken token)
    {
        long work = burner.Work;
        long started = Environment.TickCount64;
        var rows = Measure(meter, mode, stage, seconds, fromPercent, toPercent, token);
        double elapsed = (Environment.TickCount64 - started) / 1000.0;
        return (rows, (burner.Work - work) / elapsed);
    }

    /// <returns>Потолок в МГц; 0 — ограничивать не нужно.</returns>
    private int TuneFrequency(CpuMeter meter, ThermalProfile mode, CancellationToken token)
    {
        int[] steps = [0, 5400, 5200, 5000, 4800, 4600, 4400, 4200, 4000];
        for (int i = 0; i < steps.Length; i++)
        {
            int progress = 84 + 15 * i / steps.Length;
            _profiles.ApplyTestFrequency(mode, steps[i]);
            Measure(meter, mode, "Остывание", i == 0 ? 12 : 3, progress, progress, token);

            string name = steps[i] == 0 ? "без ограничения" : $"{steps[i]} МГц";
            List<Row> rows;
            using (new CpuBurner(threads: 1))
                rows = Measure(meter, mode, $"Одно ядро, {name}", 5, progress, progress + 1, token);
            if (rows.TakeLast(3).Max(r => r.Cpu.PackageTemp) <= TargetTemp)
                return steps[i];
        }
        return steps[^1];
    }

    private static void SetLimit(PackageLimits limits, int watts)
    {
        // PL2 = PL1: во время подбора мощность должна быть ровной
        if (limits.Write(PackageLimits.Encode(watts, watts)) != LimitResult.Ok)
            throw new InvalidOperationException("Не удалось записать лимит мощности.");
    }
}
