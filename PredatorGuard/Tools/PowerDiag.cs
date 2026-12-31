using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;
using PredatorGuard.Acer;
using PredatorGuard.Hardware;
using PredatorGuard.Native;
using PredatorGuard.Power;

namespace PredatorGuard.Tools;

/// <summary>
/// --diag: раз в секунду пишет режим Acer, мощность, лимиты, температуры и обороты и в конце называет вероятный ограничитель.
/// Только чтение.
/// --diag-modes: то же, но сам переключает режим прошивки (Quiet → Balanced → Performance) и в конце возвращает исходный.
/// Показывает, меняет ли режим хоть что-нибудь. Схему Windows (EPP, частоту) не трогает.
/// Копия вывода — %ProgramData%\PredatorGuard\diag.txt.
/// </summary>
internal static class PowerDiag
{
    private const int SettleSeconds = 10;      // начало нагрузки не учитываем: там ещё работает кратковременный PL2
    private const int SecondsPerMode = 30;

    private static readonly ThermalProfile[] TestModes =
        [ThermalProfile.Quiet, ThermalProfile.Balanced, ThermalProfile.Performance];

    private sealed record Sample(
        string Mode, double Watts, double Load, double? LimitWatts, double? MmioPl1, double? BatteryWatts,
        bool Thermal, bool PowerLimited);

    public static int Run(IntelMsr msr, int seconds, bool testModes)
    {
        using var file = OpenFile(out string path);
        void Out(string text)
        {
            Log.Line(text);
            try { file?.WriteLine(text); } catch (IOException) { /* файл не критичен */ }
        }

        // Ctrl+C не должен оставить чужой режим и потерять вывод: только просим цикл закончиться
        bool stop = false;
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; Volatile.Write(ref stop, true); };
        Console.CancelKeyPress += onCancel;

        AcerGaming? acer = null;
        try { acer = AcerGaming.Open(); }
        catch (AcerWmiException ex) { Log.Warn($"Acer WMI: {ex.Message}"); }

        var mchbar = IntelMchbar.TryOpen(out string mmioReason);

        try
        {
            ThermalProfile? initial = ReadMode(acer);
            if (testModes)
            {
                if (acer is null || initial is null)
                {
                    Log.Error("Режим Acer не читается — проверка режимов невозможна.");
                    return 1;
                }
                if (PowerEvents.GetCurrentSource() != PowerSource.Ac)
                {
                    Log.Error("Проверка режимов имеет смысл только от сети.");
                    return 1;
                }
                seconds = TestModes.Length * SecondsPerMode;
            }

            var units = msr.TryRead(IntelMsr.MSR_RAPL_POWER_UNIT, out ulong u) ? RaplUnits.FromMsr(u) : RaplUnits.Default;
            int tjMax = PrintHeader(msr, mchbar, mmioReason, units, Out);

            var samples = new List<Sample>();
            try
            {
                Out("");
                Out("время     режим        пит. бат% бат.Вт | CPU%    Вт | пакет  EC CPU/GPU | обороты CPU/GPU | PL1 MSR  PL1 MMIO | флаги");

                msr.TryRead(IntelMsr.MSR_PKG_ENERGY_STATUS, out ulong energy);
                Kernel32.GetSystemTimes(out long idle, out long kernel, out long user);
                var clock = Stopwatch.StartNew();

                for (int i = 0; i < seconds && !Volatile.Read(ref stop); i++)
                {
                    if (testModes && i % SecondsPerMode == 0)
                    {
                        var wanted = TestModes[i / SecondsPerMode];
                        var actual = acer!.SetProfile(wanted);
                        Out($"── Включаю {wanted}, прошивка ответила: {actual}");
                    }

                    Thread.Sleep(1000);

                    if (!msr.TryRead(IntelMsr.MSR_PKG_ENERGY_STATUS, out ulong energyNow))
                    {
                        Log.Error("MSR 0x611 не читается — диагностика прервана.");
                        return 1;
                    }
                    double watts = ((energyNow - energy) & 0xFFFF_FFFF) * units.EnergyUnit / clock.Elapsed.TotalSeconds;
                    energy = energyNow;
                    clock.Restart();

                    Kernel32.GetSystemTimes(out long idleNow, out long kernelNow, out long userNow);
                    long total = kernelNow - kernel + (userNow - user);   // kernel включает idle
                    double load = total > 0 ? 100.0 * (total - (idleNow - idle)) / total : 0;
                    (idle, kernel, user) = (idleNow, kernelNow, userNow);

                    samples.Add(Measure(msr, mchbar, acer, units, tjMax, watts, load, Out));
                }
            }
            finally
            {
                if (testModes && acer is not null && initial is { } back)
                {
                    try { Out($"── Возвращаю режим: {acer.SetProfile(back, allowTurbo: true)}"); }
                    catch (AcerWmiException ex) { Log.Error($"Режим {back} не возвращён: {ex.Message}"); }
                }
            }

            Out("");
            if (testModes) ModesVerdict(samples, Out);
            else Verdict(samples, Out);
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            mchbar?.Dispose();
            acer?.Dispose();
        }

        if (file is not null)
            Log.Ok($"Сохранено: {path}");
        return 0;
    }

    // ── Заголовок: система, лимиты, драйверы ─────────────────────────────────

    /// <returns>TjMax.</returns>
    private static int PrintHeader(IntelMsr msr, IntelMchbar? mchbar, string mmioReason, RaplUnits units, Action<string> output)
    {
        int tjMax = 100;
        output($"PredatorGuard --diag, {DateTime.Now:yyyy-MM-dd HH:mm:ss}, {CpuInfo.Brand}");

        foreach (string s in Query(@"root\CIMV2", "SELECT Model FROM Win32_ComputerSystem", o => $"Модель: {o["Model"]}")) output(s);
        foreach (string s in Query(@"root\CIMV2", "SELECT SMBIOSBIOSVersion FROM Win32_BIOS", o => $"BIOS: {o["SMBIOSBIOSVersion"]}")) output(s);

        if (msr.TryRead(IntelMsr.IA32_TEMPERATURE_TARGET, out ulong target))
        {
            tjMax = (int)((target >> 16) & 0xFF);
            int offset = (int)((target >> 24) & 0x3F);
            output($"TjMax {tjMax} °C, смещение TCC {offset} °C → троттлинг примерно с {tjMax - offset} °C");
        }

        if (msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong pl))
            PrintLimit("MSR 0x610 ", pl, units, output);
        if (mchbar is null)
            output($"Лимит MMIO не читается: {mmioReason}");
        else if (mchbar.TryReadPowerLimit(out ulong mmio))
            PrintLimit("MMIO 59A0 ", mmio, units, output);
        if (msr.TryRead(IntelMsr.MSR_PP0_POWER_LIMIT, out ulong pp0))
            output($"Лимит ядер (0x638) = 0x{pp0:X16}: {PowerLimit.Describe((uint)pp0, units)}");
        if (msr.TryRead(IntelMsr.MSR_VR_CURRENT_CONFIG, out ulong vr))
            output($"PL4/ток (0x601) = 0x{vr:X16}");

        try
        {
            var scheme = PowerPlan.GetActiveScheme();
            output($"Схема «{PowerPlan.GetSchemeName(scheme)}»: EPP P-ядер {PowerPlan.Read(scheme, PowerPlan.PerfEpp1).Ac} %, " +
                   $"макс. {PowerPlan.Read(scheme, PowerPlan.ProcFreqMax1).Ac} МГц (от сети)");
        }
        catch (System.ComponentModel.Win32Exception ex) { output($"Схема питания: {ex.Message}"); }

        // Intel DTT/IPF раздаёт лимиты режимов в MMIO, NVIDIA Platform Controllers делит мощность между CPU и GPU
        string[] words = ["Dynamic Tuning", "Innovation Platform", "Dynamic Platform", "NVIDIA Platform", "Acer", "Predator"];
        bool Interesting(object? text) =>
            text is string s && words.Any(w => s.Contains(w, StringComparison.OrdinalIgnoreCase));

        output("");
        output("Службы (Intel DTT/IPF, NVIDIA, Acer):");
        PrintList(Query(@"root\CIMV2", "SELECT Name, DisplayName, State, StartMode FROM Win32_Service",
            o => Interesting(o["DisplayName"]) ? $"  {o["Name"]} — {o["DisplayName"]}: {o["State"]}, запуск {o["StartMode"]}" : null), output);

        bool managerBroken = false;
        output("Устройства (Intel DTT/IPF, NVIDIA, Acer) и ACPI-устройства с ошибкой:");
        PrintList(Query(@"root\CIMV2", "SELECT Name, DeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity", o =>
        {
            int code = Convert.ToInt32(o["ConfigManagerErrorCode"] ?? 0, CultureInfo.InvariantCulture);
            string id = o["DeviceID"] as string ?? "";
            string hardwareId = id.Split('\\').ElementAtOrDefault(1) ?? "";
            if (code != 0 && hardwareId == "INTC10A0")
                managerBroken = true;
            bool broken = code != 0 && id.StartsWith(@"ACPI\", StringComparison.OrdinalIgnoreCase);
            return Interesting(o["Name"]) || broken
                ? $"  {o["Name"] ?? KnownDevice(hardwareId)} [{hardwareId}]: {(code == 0 ? "работает" : $"ОШИБКА, код {code}")}"
                : null;
        }), output);
        if (managerBroken)
            output("ВНИМАНИЕ: у главного устройства Intel DTT/IPF (INTC10A0) нет драйвера — лимиты режимов Acer применять некому. " +
                   "Поставьте драйвер DPTF со страницы поддержки Acer для этой модели.");

        return tjMax;
    }

    /// <summary>Имена ACPI-устройств, которые без драйвера видны как «Неизвестное устройство».</summary>
    private static string KnownDevice(string hardwareId) => hardwareId switch
    {
        "INTC10A0" => "Intel IPF Manager (главное устройство DTT)",
        "INTC10A1" => "Intel IPF Generic Participant (датчик DTT)",
        "INTC1070" => "Intel HID Event Filter",
        _ => "без имени",
    };

    private static void PrintLimit(string label, ulong raw, RaplUnits units, Action<string> output) =>
        output($"{label}= 0x{raw:X16}{(PowerLimit.IsLocked(raw) ? " LOCK" : "")}: " +
               $"PL1 {PowerLimit.Describe((uint)raw, units)}; PL2 {PowerLimit.Describe((uint)(raw >> 32), units)}");

    private static void PrintList(List<string> lines, Action<string> output)
    {
        if (lines.Count == 0)
            output("  не найдено");
        foreach (string line in lines)
            output(line);
    }

    /// <summary>Строки WMI-запроса; format возвращает null, если запись не нужна.</summary>
    internal static List<string> Query(string scope, string wql, Func<ManagementBaseObject, string?> format)
    {
        var lines = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, wql);
            using var results = searcher.Get();
            foreach (ManagementBaseObject o in results)
            {
                using (o)
                {
                    if (format(o) is { } line)
                        lines.Add(line);
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            lines.Add($"  WMI: {ex.Message}");
        }
        return lines;
    }

    // ── Одно измерение ───────────────────────────────────────────────────────

    private static Sample Measure(IntelMsr msr, IntelMchbar? mchbar, AcerGaming? acer, RaplUnits units, int tjMax,
        double watts, double load, Action<string> output)
    {
        msr.TryRead(IntelMsr.IA32_PACKAGE_THERM_STATUS, out ulong therm);
        int package = tjMax - (int)((therm >> 16) & 0x7F);
        bool thermal = (therm & 1) != 0;
        bool prochot = (therm & (1 << 2)) != 0;
        bool powerLimited = (therm & (1 << 10)) != 0;

        double? msrPl1 = msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong pl) ? Pl1(pl, units) : null;
        double? mmioPl1 = mchbar is not null && mchbar.TryReadPowerLimit(out ulong mm) ? Pl1(mm, units) : null;

        ThermalProfile? mode = ReadMode(acer);
        double? modePl1 = mode is { } m ? ModePlan.FirmwarePl1Watts(m) : null;
        double? limit = Min(msrPl1, mmioPl1 ?? modePl1);

        Kernel32.GetSystemPowerStatus(out var power);
        string source = power.ACLineStatus switch { 1 => "сеть", 0 => "бат.", _ => "?" };
        double? battery = BatteryWatts();

        string flags = string.Join(" ", new[]
        {
            thermal ? "ТЕПЛО" : null,
            prochot ? "PROCHOT" : null,
            powerLimited ? "ЛИМИТ_МОЩНОСТИ" : null,
        }.Where(f => f is not null));

        string Sensor(byte id) => Text(ReadSensor(acer, id));
        output($"{DateTime.Now:HH:mm:ss}  {mode?.ToString() ?? "?",-12} {source,-4} {power.BatteryLifePercent,3}% {Text(battery),6} | " +
               $"{load,3:F0}% {watts,6:F1} | {package,3} °C " +
               $"{Sensor(AcerGaming.SensorCpuTemp),4}/{Sensor(AcerGaming.SensorGpuTemp),-4}  | " +
               $"{Sensor(AcerGaming.SensorCpuFan),6}/{Sensor(AcerGaming.SensorGpuFan),-6}   | " +
               $"{Text(msrPl1),6}   {Text(mmioPl1),6}  | {flags}");

        return new Sample(mode?.ToString() ?? "?", watts, load, limit, mmioPl1, battery, thermal, powerLimited);
    }

    /// <summary>Мощность батареи: плюс — заряд, минус — разряд. Разряд от сети под нагрузкой значит, что блока питания не хватает.</summary>
    internal static double? BatteryWatts()
    {
        double? result = null;
        Query(@"root\WMI", "SELECT ChargeRate, DischargeRate FROM BatteryStatus", o =>
        {
            double charge = Convert.ToDouble(o["ChargeRate"] ?? 0, CultureInfo.InvariantCulture);
            double discharge = Convert.ToDouble(o["DischargeRate"] ?? 0, CultureInfo.InvariantCulture);
            if (charge is >= 0 and < 1_000_000 && discharge is >= 0 and < 1_000_000)   // мВт; прочее — «неизвестно»
                result = (charge - discharge) / 1000;
            return null;
        });
        return result;
    }

    // ── Выводы ───────────────────────────────────────────────────────────────

    private static void Verdict(List<Sample> samples, Action<string> output)
    {
        var loaded = samples.Where(s => s.Load >= 90).Skip(SettleSeconds).ToList();
        if (loaded.Count < 10)
        {
            output($"Вывод: нагрузки ≥ 90 % было меньше {SettleSeconds + 10} с — причину ограничения определить нельзя. " +
                   "Запустите Cinebench (многопоток) и повторите.");
            return;
        }

        // Режимы считаем отдельно: если во время записи нажать кнопку режима, усреднять их вместе нельзя
        foreach (var group in loaded.GroupBy(s => s.Mode))
        {
            var list = group.ToList();
            double watts = list.Average(s => s.Watts);
            double? limit = list.Min(s => s.LimitWatts);
            double thermal = list.Count(s => s.Thermal) / (double)list.Count;
            double limited = list.Count(s => s.PowerLimited) / (double)list.Count;

            string reason =
                limit is null ? "лимит этого режима неизвестен"
                : thermal > 0.3 ? "ограничивает температура: смотрите обороты и охлаждение"
                : watts >= limit * 0.9 ? "процессор выбирает свой PL1 — так и должно быть"
                : limited > 0.5 ? "держит лимит, которого нет в PL1 ни MSR, ни MMIO: EC, блок питания или DTT"
                : "явного ограничителя не видно";

            output($"Вывод, {group.Key} ({list.Count} с под нагрузкой): в среднем {watts:F0} Вт, пик {list.Max(s => s.Watts):F0} Вт, " +
                   $"действующий PL1 {Text(limit)} Вт; тепловой троттлинг {thermal:P0}, лимит мощности {limited:P0} — {reason}.");

            if (Enum.TryParse(group.Key, out ThermalProfile mode) && ModePlan.FirmwarePl1Watts(mode) is { } expected
                && list[^1].MmioPl1 is { } mmio && Math.Abs(mmio - expected) > 2)
                output($"  PL1 в MMIO {mmio:F0} Вт, а для {mode} ожидается {expected}: лимиты режима никто не применил (обычно это делает Intel DTT).");
        }
        PrintBattery(loaded, output);
    }

    private static void ModesVerdict(List<Sample> samples, Action<string> output)
    {
        var averages = new List<double>();
        bool spike = false, belowNormal = false;

        foreach (var chunk in samples.Chunk(SecondsPerMode))
        {
            // нагрузка в начале отрезка тоже нужна, иначе «скачок» окажется просто стартом теста
            var early = chunk.Take(5).Where(s => s.Load >= 90).ToList();
            var late = chunk.Skip(SettleSeconds).Where(s => s.Load >= 90).ToList();
            if (early.Count < 3 || late.Count < 10)
            {
                output($"{chunk[0].Mode}: мало нагрузки ≥ 90 % — отрезок не учтён.");
                continue;
            }

            double average = late.Average(s => s.Watts);
            double peak = early.Max(s => s.Watts);
            averages.Add(average);
            spike |= peak > average * 1.4;
            belowNormal |= Enum.TryParse(chunk[^1].Mode, out ThermalProfile mode)
                           && ModePlan.FirmwarePl1Watts(mode) is { } normal && average < normal * 0.8;
            output($"{chunk[^1].Mode}: сразу после переключения до {peak:F0} Вт, затем в среднем {average:F0} Вт, PL1 в MMIO {Text(late[^1].MmioPl1)} Вт.");
        }

        if (averages.Count < TestModes.Length)
            output("Вывод: данных не хватает. Запустите многопоточный Cinebench на 10 минут и повторите.");
        else if (spike)
            output("Вывод: после смены режима мощность подскакивает и снова падает — лимит возвращает сама прошивка (EC).");
        else if (averages.Max() - averages.Min() < 5)
            output("Вывод: мощность не зависит от режима — лимит держит что-то поверх режимов: EC (блок питания, сброс EC) или DTT.");
        else if (belowNormal)
            output("Вывод: режим меняет мощность, но она намного ниже обычных 55/85/95 Вт — прошивка (EC) держит пониженный набор лимитов.");
        else
            output("Вывод: режим меняет мощность, лимиты похожи на обычные.");

        PrintBattery(samples.Where(s => s.Load >= 90).ToList(), output);
    }

    private static void PrintBattery(List<Sample> loaded, Action<string> output)
    {
        var rates = loaded.Where(s => s.BatteryWatts is not null).Select(s => s.BatteryWatts!.Value).ToList();
        if (rates.Count > 0 && rates.Average() < -3)
            output($"Под нагрузкой батарея отдаёт в среднем {-rates.Average():F0} Вт при питании от сети: блока питания не хватает или он не опознан.");
    }

    // ── Мелочи ───────────────────────────────────────────────────────────────

    private static double? Pl1(ulong raw, RaplUnits units) =>
        (raw & (1UL << 15)) != 0 ? (raw & 0x7FFF) * units.PowerUnit : null;   // null — лимит выключен

    private static double? Min(double? a, double? b) =>
        a is { } x && b is { } y ? Math.Min(x, y) : a ?? b;

    private static string Text(double? value) => value is { } v ? v.ToString("F0") : "—";

    private static ThermalProfile? ReadMode(AcerGaming? acer)
    {
        try { return acer?.GetProfile(); }
        catch (AcerWmiException) { return null; }
    }

    private static int? ReadSensor(AcerGaming? acer, byte id)
    {
        try { return acer?.ReadSensor(id); }
        catch (AcerWmiException) { return null; }
    }

    private static StreamWriter? OpenFile(out string path)
    {
        path = Path.Combine(Log.LogDirectory, "diag.txt");
        try
        {
            Directory.CreateDirectory(Log.LogDirectory);
            return new StreamWriter(path, append: false, Encoding.UTF8) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"diag.txt не создан: {ex.Message}");
            return null;
        }
    }
}
