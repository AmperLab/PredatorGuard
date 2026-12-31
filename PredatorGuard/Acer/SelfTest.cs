using PredatorGuard.Hardware;
using PredatorGuard.Shared;
using PredatorGuard.Tools;

namespace PredatorGuard.Acer;

/// <summary>Самотест: 10 секунд простоя, 45 секунд полной нагрузки, затем вывод. Настройки не меняет.</summary>
internal sealed partial class TestRunner
{
    private const int SteadySeconds = 20;    // вывод — по последним секундам: в начале ещё действует кратковременный лимит
    private const int FastFanRpm = 6000;     // максимум вентиляторов PHN16-72 — около 7500

    private void RunSelfTest(CancellationToken token)
    {
        ThermalProfile mode = _gaming.GetProfile();
        var meter = new CpuMeter(_msr);
        Write($"Самотест. Режим {mode}, PL1 в MSR {meter.ReadPl1():F0} Вт.");

        var configuration = CheckConfiguration(mode);
        var idle = Measure(meter, mode, "Простой", 10, 0, 18, token);
        List<Row> load;
        using (new CpuBurner())
            load = Measure(meter, mode, "Нагрузка", 45, 18, 99, token);

        double? firmware = ModePlan.FirmwarePl1Watts(mode);
        double? limit = meter.ReadPl1();
        double? expected = firmware is { } f ? Math.Min(f, limit ?? f) : null;

        var findings = Evaluate(mode, expected, idle, load);
        if (firmware is { } full && limit is { } own && own < full * 0.95)
            findings.Add(Info($"Цель снижена вашей настройкой: {own:F0} Вт вместо заводских {full:F0}. " +
                              "Вывод верен для сниженной мощности, полную мощность охлаждения он не проверяет."));
        findings.AddRange(configuration);
        Publish(findings, "Всё в порядке", "Работает, но есть замечания", "Нужно разобраться");
    }

    private List<TestFinding> CheckConfiguration(ThermalProfile mode)
    {
        var findings = new List<TestFinding>();
        if (_msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong raw))
        {
            bool locked = PowerLimit.IsLocked(raw);
            if (_options.NoLock)
                findings.Add(PowerLimit.Matches(raw, _profiles.ExpectedLimits(mode))
                    ? Ok("Лимиты мощности действуют, программа за ними следит.")
                    : locked
                        ? Warn("Лимиты заблокированы старым профилем. Перезагрузите компьютер.")
                        : Warn("Лимиты мощности изменила другая программа. PredatorGuard вернёт их в течение 5 минут."));
            else if (!locked)
                findings.Add(Bad("Лимиты мощности не заблокированы: их может изменить другая программа. Перезапустите PredatorGuard."));
            else if (!_options.LockOnly && !PowerLimit.Matches(raw, _options.Profile.BuildLockedPowerLimit()))
                findings.Add(Warn($"Заблокированы не те лимиты, что в профиле {_options.Profile.Name}. Перезагрузите компьютер."));
            else
                findings.Add(Ok("Лимиты мощности записаны и заблокированы."));
        }

        string? wanted = _store.Current.AcProfile;
        string actual = mode.ToString();
        if (wanted is not null && wanted != actual)
            findings.Add(Info($"Сейчас включён режим «{ProfileNames.Title(actual)}», а для сети выбран «{ProfileNames.Title(wanted)}»."));

        // без этого драйвера лимиты режимов Acer никто не применяет
        var codes = PowerDiag.Query(@"root\CIMV2",
            "SELECT ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID LIKE '%INTC10A0%'",
            o => Convert.ToString(o["ConfigManagerErrorCode"], System.Globalization.CultureInfo.InvariantCulture));
        if (codes.Count > 0 && int.TryParse(codes[0], out int code))   // не число — ошибка самого запроса, судить не по чему
            findings.Add(code == 0
                ? Ok("Драйвер Intel DTT работает.")
                : Bad($"Драйвер Intel DTT не работает (код {code}): лимиты режимов не применяются. Установите DPTF с сайта Acer."));
        return findings;
    }

    /// <param name="expected">Мощность, на которую режим рассчитан; null — для режима нет эталона.</param>
    private static List<TestFinding> Evaluate(ThermalProfile mode, double? expected, List<Row> idle, List<Row> load)
    {
        var result = new List<TestFinding>();
        var steady = load.TakeLast(SteadySeconds).ToList();
        double watts = steady.Average(r => r.Cpu.Watts);
        int peak = steady.Max(r => r.Cpu.PackageTemp);
        double thermal = steady.Count(r => r.Cpu.Thermal) / (double)steady.Count;
        int fan = steady.Max(r => Math.Max(r.CpuFan ?? 0, r.GpuFan ?? 0));
        bool hot = thermal > 0.2;

        // 1. Мощность
        if (steady.Average(r => r.Cpu.Load) < 90)
            result.Add(Warn("Не удалось полностью загрузить процессор: вывод о мощности неточный. Закройте тяжёлые программы и повторите."));
        else if (expected is not { } target)
            result.Add(Info($"Под нагрузкой {watts:F0} Вт. Для режима «{ProfileNames.Title(mode.ToString())}» нет эталона — запустите тест в «Производительном»."));
        else if (!hot && IsClamped(mode, watts, target))
            result.Add(Bad($"Прошивка держит процессор на минимуме: {watts:F0} Вт вместо {target:F0}. Стоит разбираться: " +
                           "пришлите журнал PredatorGuard.log. Однажды лимит снялся после загрузки с флешки Ubuntu."));
        else if (watts >= target * 0.85)
            result.Add(Ok($"Мощность в норме: {watts:F0} Вт при цели {target:F0}."));
        else if (hot)
            result.Add(Warn($"Мощность ниже цели из-за нагрева: {watts:F0} Вт вместо {target:F0}."));
        else
            result.Add(Warn($"Мощность ниже цели: {watts:F0} Вт вместо {target:F0}, при этом перегрева нет. Повторите тест; если так же — пришлите отчёт."));

        // 2. Нагрев
        if (hot)
            result.Add(fan is > 0 and < FastFanRpm
                ? Warn($"Процессор упирается в температуру ({peak} °C), но вентиляторы крутятся только на {fan} об/мин. Включите им «Кривую» или «Максимум».")
                : Bad($"Процессор упирается в температуру: {peak} °C при {watts:F0} Вт" +
                      $"{(fan > 0 ? $" и {fan} об/мин" : "")}. Нужно обслужить охлаждение, а пока поможет автоподстройка мощности."));
        else if (peak >= 95)
            result.Add(Warn($"Под нагрузкой горячо: до {peak} °C, но без троттлинга."));
        else
            result.Add(Ok($"Температура под нагрузкой в норме: до {peak} °C."));

        // 3. Простой
        double idleLoad = idle.Average(r => r.Cpu.Load);
        int idlePeak = idle.Max(r => r.Cpu.PackageTemp);
        if (idleLoad > 15)
            result.Add(Info($"Перед тестом процессор был занят на {idleLoad:F0} %, поэтому простой не оценён."));
        else if (idlePeak >= 85)
            result.Add(Warn($"В простое температура подскакивала до {idlePeak} °C. Снизить частоту поможет автоподстройка."));
        else
            result.Add(Ok($"Простой спокойный: до {idlePeak} °C, {idle.Average(r => r.Cpu.Watts):F0} Вт."));

        // 4. Питание
        var battery = steady.Where(r => r.BatteryWatts is not null).Select(r => r.BatteryWatts!.Value).ToList();
        if (battery.Count > 0 && battery.Average() < -3)
            result.Add(Warn($"От сети батарея разряжается на {-battery.Average():F0} Вт: блока питания не хватает."));

        return result;
    }

    /// <summary>Прошивка держит CPU на минимуме режима (25/35/45/60 Вт), хотя ему разрешено заметно больше.</summary>
    private static bool IsClamped(ThermalProfile mode, double watts, double target) =>
        ModePlan.FirmwareMinWatts(mode) is { } minimum && watts <= minimum * 1.12 && watts < target * 0.85;
}
