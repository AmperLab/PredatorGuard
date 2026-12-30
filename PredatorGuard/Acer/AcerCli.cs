using System.Diagnostics;

namespace PredatorGuard.Acer;

/// <summary>Консольные команды для проверки и ручного управления (без демона).</summary>
public static class AcerCli
{
    public static bool TryParseProfile(string name, out ThermalProfile profile)
    {
        switch (name.Trim().ToLowerInvariant())
        {
            case "eco": profile = ThermalProfile.Eco; return true;
            case "quiet": profile = ThermalProfile.Quiet; return true;
            case "balanced": profile = ThermalProfile.Balanced; return true;
            case "performance": profile = ThermalProfile.Performance; return true;
            case "turbo": profile = ThermalProfile.Turbo; return true;
            default: profile = default; return false;
        }
    }

    public static string ProfileNames => "eco, quiet, balanced, performance, turbo";

    /// <summary>Только чтение: что есть в WMI и что отвечает железо. Ничего не пишет.</summary>
    public static int Probe()
    {
        Log.Line("── Acer WMI (только чтение) ───────────────────────");

        AcerGaming gaming;
        try
        {
            gaming = AcerGaming.Open();
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }

        using (gaming)
        {
            Log.Ok($"Класс {AcerWmi.ClassName} найден, экземпляр: {gaming.Wmi.InstanceName}");
            Log.Line("Методы (id → имя в MOF, тип входа/выхода):");
            foreach (var line in gaming.Wmi.DescribeMethods())
                Log.Line(line);

            Log.Line();
            Try("Профиль (код)", () => $"0x{gaming.GetProfileRaw():X2}");
            Try("Профиль", () => gaming.GetProfile().ToString());
            Try("Вентилятор CPU, режим", () => gaming.GetFanMode(FanId.Cpu).ToString());
            Try("Вентилятор GPU, режим", () => gaming.GetFanMode(FanId.Gpu).ToString());
            Try("Вентилятор CPU, скорость", () => $"{gaming.GetFanSpeedPercent(FanId.Cpu)} %");
            Try("Вентилятор GPU, скорость", () => $"{gaming.GetFanSpeedPercent(FanId.Gpu)} %");
            Try("Датчики (маска)", () => $"0x{gaming.SupportedSensors():X4}");
            Try("CPU, температура", () => Sensor(gaming, AcerGaming.SensorCpuTemp, "°C"));
            Try("GPU, температура", () => Sensor(gaming, AcerGaming.SensorGpuTemp, "°C"));
            Try("CPU, обороты", () => Sensor(gaming, AcerGaming.SensorCpuFan, "RPM"));
            Try("GPU, обороты", () => Sensor(gaming, AcerGaming.SensorGpuFan, "RPM"));
        }

        Log.Line();
        try
        {
            var classes = ModeKeyListener.FindEventClasses();
            if (classes.Count > 0)
                Log.Ok($"Класс события кнопки (GUID {ModeKeyListener.EventGuid}): {string.Join(", ", classes)}");
            else
                Log.Warn($"Класс события с GUID {ModeKeyListener.EventGuid} не найден.");
        }
        catch (AcerWmiException ex)
        {
            Log.Warn(ex.Message);
        }

        Log.Line("───────────────────────────────────────────────────");
        return 0;
    }

    private static string Sensor(AcerGaming g, byte id, string unit)
    {
        int? v = g.ReadSensor(id);
        return v is null ? "не поддерживается" : $"{v} {unit}";
    }

    private static void Try(string label, Func<string> read)
    {
        try
        {
            Log.Line($"  {label,-26}: {read()}");
        }
        catch (Exception ex)
        {
            Log.Warn($"  {label,-26}: ошибка — {ex.Message}");
        }
    }

    /// <summary>Без имени — показать текущий профиль, с именем — установить.</summary>
    public static int Profile(string? name, bool allowTurbo)
    {
        try
        {
            using var gaming = AcerGaming.Open();
            if (name is null)
            {
                Log.Line($"Текущий профиль: {gaming.GetProfile()}");
                return 0;
            }

            if (!TryParseProfile(name, out var profile))
            {
                Log.Error($"Неизвестный профиль '{name}'. Доступны: {ProfileNames}");
                return 1;
            }

            var before = gaming.GetProfile();
            gaming.SetProfile(profile, allowTurbo);
            Log.Ok($"Профиль: {before} → {gaming.GetProfile()}");
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    /// <summary>--fan auto | turbo | custom &lt;cpu%&gt; &lt;gpu%&gt;</summary>
    public static int Fan(string mode, int? cpu, int? gpu, bool allowLow)
    {
        try
        {
            using var gaming = AcerGaming.Open();
            FanMode expected;

            switch (mode.ToLowerInvariant())
            {
                case "auto":
                    expected = FanMode.Auto;
                    gaming.SetFanMode(FanMode.Auto);
                    break;
                case "turbo":
                    expected = FanMode.Turbo;
                    gaming.SetFanMode(FanMode.Turbo);
                    break;
                case "custom":
                    if (cpu is null || gpu is null)
                    {
                        Log.Error("--fan custom требует два числа: проценты CPU и GPU, например: --fan custom 60 60");
                        return 1;
                    }
                    expected = FanMode.Custom;
                    // На этой прошивке запись скорости сама режим НЕ меняет (проверено на PHN16-72):
                    // сначала задаём скорости, затем явно переключаем оба вентилятора в Custom.
                    gaming.SetFanSpeedPercent(FanId.Cpu, cpu.Value, allowLow);
                    gaming.SetFanSpeedPercent(FanId.Gpu, gpu.Value, allowLow);
                    gaming.SetFanMode(FanMode.Custom);
                    break;
                default:
                    Log.Error($"Неизвестный режим '{mode}'. Доступны: auto, turbo, custom");
                    return 1;
            }

            var cpuMode = gaming.GetFanMode(FanId.Cpu);
            var gpuMode = gaming.GetFanMode(FanId.Gpu);
            Log.Ok($"Вентиляторы: CPU {cpuMode} ({gaming.GetFanSpeedPercent(FanId.Cpu)} %), " +
                   $"GPU {gpuMode} ({gaming.GetFanSpeedPercent(FanId.Gpu)} %)");

            if (cpuMode != expected || gpuMode != expected)
                Log.Warn($"Режим не принят прошивкой (ожидался {expected}). Пришлите вывод — подберём другой способ.");

            if (expected != FanMode.Auto)
            {
                // Дать вентиляторам время набрать обороты и показать фактические RPM
                Thread.Sleep(4000);
                Log.Line($"  Через 4 с: CPU {Sensor(gaming, AcerGaming.SensorCpuFan, "RPM")}, GPU {Sensor(gaming, AcerGaming.SensorGpuFan, "RPM")}");
                Log.Warn("Ручной режим остаётся, пока не вернёте авто: PredatorGuard.exe --fan auto");
            }
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    // ── Исследование: только методы Get* ─────────────────────────────────────

    public static bool TryParseNumber(string text, out ulong value)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out value);
        return ulong.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseHexBytes(string text, out byte[] bytes)
    {
        var clean = new string(text.Where(Uri.IsHexDigit).ToArray());
        bytes = [];
        if (clean.Length == 0 || clean.Length % 2 != 0)
            return false;
        bytes = Convert.FromHexString(clean);
        return true;
    }

    /// <summary>Вызвать любой метод Get* и показать сырой ответ. Ничего не пишет.</summary>
    public static int Get(int methodId, ulong input, byte[]? inputBytes)
    {
        try
        {
            using var gaming = AcerGaming.Open();
            var spec = gaming.Wmi.GetSpec(methodId);
            if (spec is null)
            {
                Log.Error($"Метода с id={methodId} нет. Список: --acer-probe");
                return 1;
            }
            if (!spec.Name.StartsWith("Get", StringComparison.Ordinal))
            {
                Log.Error($"{spec.Name}: через --acer-get разрешены только методы Get*. Запись — отдельными командами.");
                return 1;
            }

            int width = spec.InType == System.Management.CimType.UInt64 ? 8 : 4;
            var result = gaming.Wmi.CallBytes(methodId, input, width, inputBytes);
            Log.Ok($"{spec.Name} (id {methodId}), вход {(inputBytes is null ? $"0x{input:X}" : BitConverter.ToString(inputBytes))}:");
            PrintDump(result);
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    /// <summary>GetCPUOverclockingProfile (id 25): только чтение, пробуем несколько размеров входного массива.</summary>
    public static int Oc()
    {
        try
        {
            using var gaming = AcerGaming.Open();
            var spec = gaming.Wmi.GetSpec(25);
            if (spec is null || !spec.Name.Equals("GetCPUOverclockingProfile", StringComparison.Ordinal))
            {
                Log.Error("Метод GetCPUOverclockingProfile (id 25) не найден.");
                return 1;
            }

            var sizes = new List<int>();
            var m = System.Text.RegularExpressions.Regex.Match(spec.InQuals, @"\d+");
            if (m.Success && int.TryParse(m.Value, out int declared) && declared is > 0 and <= 256)
                sizes.Add(declared);
            foreach (int n in new[] { 1, 4, 8, 16 })
                if (!sizes.Contains(n)) sizes.Add(n);

            Log.Line($"Вход {spec.InName}: {spec.InType}[] [{spec.InQuals}], пробую размеры: {string.Join(", ", sizes)}");

            foreach (int size in sizes)
            {
                try
                {
                    var result = gaming.Wmi.CallBytes(25, 0, 0, new byte[size]);
                    Log.Ok($"GetCPUOverclockingProfile: ответ получен при входе из {size} нулевых байт:");
                    PrintDump(result);
                    return 0;
                }
                catch (AcerWmiException ex)
                {
                    Log.Warn($"  размер {size}: {ex.Message}");
                }
            }

            Log.Error("Ни один размер не подошёл. Пришлите вывод — добавлю точный размер.");
            return 1;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    private static void PrintDump(byte[] data)
    {
        Log.Line($"  длина: {data.Length} байт");
        if (data.Length == 0)
            return;

        for (int off = 0; off < data.Length; off += 16)
        {
            var chunk = data.Skip(off).Take(16).ToArray();
            Log.Line($"  {off:X4}: {BitConverter.ToString(chunk).Replace('-', ' ')}");
        }

        if (data.Length <= 8)
        {
            ulong v = 0;
            for (int i = 0; i < data.Length; i++) v |= (ulong)data[i] << (8 * i);
            Log.Line($"  как число (LE): 0x{v:X} = {v}");
        }
        else
        {
            var words = new List<string>();
            for (int i = 0; i + 4 <= data.Length; i += 4)
                words.Add(BitConverter.ToUInt32(data, i).ToString());
            Log.Line($"  как uint32 LE: {string.Join(", ", words)}");
        }
    }

    // ── Подсветка клавиатуры ─────────────────────────────────────────────────

    private static bool TryByte(IReadOnlyList<string> a, int i, int def, out byte value, string name, int max = 255)
    {
        value = (byte)def;
        if (i >= a.Count)
            return true;
        if (!int.TryParse(a[i], out int v) || v < 0 || v > max)
        {
            Log.Error($"{name}: нужно число 0–{max}, получено '{a[i]}'.");
            return false;
        }
        value = (byte)v;
        return true;
    }

    /// <summary>--kb-static &lt;зона 1-4|all&gt; &lt;R&gt; &lt;G&gt; &lt;B&gt;</summary>
    public static int KbStatic(IReadOnlyList<string> a)
    {
        if (a.Count < 4)
        {
            Log.Error("Использование: --kb-static <зона 1-4 | all> <R> <G> <B>, например: --kb-static all 255 0 0");
            return 1;
        }

        byte mask;
        if (a[0].Equals("all", StringComparison.OrdinalIgnoreCase))
            mask = 0x0F;
        else if (int.TryParse(a[0], out int zone) && zone is >= 1 and <= 8)
            mask = (byte)(1 << (zone - 1));
        else
        {
            Log.Error("Зона: 1–4 (до 8) или all.");
            return 1;
        }

        if (!TryByte(a, 1, 0, out byte r, "R") || !TryByte(a, 2, 0, out byte g, "G") || !TryByte(a, 3, 0, out byte b, "B"))
            return 1;

        try
        {
            using var gaming = AcerGaming.Open();
            var lighting = new AcerLighting(gaming);
            try { Log.Line($"  состояние подсветки до: {BitConverter.ToString(lighting.ReadState())}"); }
            catch (AcerWmiException) { /* только для диагностики */ }
            lighting.SetStatic(mask, r, g, b);
            Log.Ok($"Статический цвет: маска зон 0x{mask:X2}, RGB {r},{g},{b}");
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    /// <summary>--kb-effect &lt;режим 1-5&gt; [скорость 0-9] [яркость 0-100] [R G B] [направление 1-2]</summary>
    public static int KbEffect(IReadOnlyList<string> a)
    {
        if (a.Count < 1)
        {
            Log.Error($"Использование: --kb-effect <режим> [скорость] [яркость] [R G B] [направление]. Режимы: {AcerLighting.ModeNames}");
            return 1;
        }

        if (!TryByte(a, 0, 3, out byte mode, "Режим", 5)
            || !TryByte(a, 1, 4, out byte speed, "Скорость", 9)
            || !TryByte(a, 2, 100, out byte bright, "Яркость", 100)
            || !TryByte(a, 3, 50, out byte r, "R")
            || !TryByte(a, 4, 255, out byte g, "G")
            || !TryByte(a, 5, 50, out byte b, "B")
            || !TryByte(a, 6, 1, out byte dir, "Направление", 2))
            return 1;

        if (dir < 1)
        {
            Log.Error("Направление: 1 или 2.");
            return 1;
        }

        try
        {
            using var gaming = AcerGaming.Open();
            new AcerLighting(gaming).SetEffect(mode, speed, bright, dir, r, g, b);
            Log.Ok($"Эффект {mode}: скорость {speed}, яркость {bright}, RGB {r},{g},{b}, направление {dir}");
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    /// <summary>--kb-brightness &lt;0-100&gt;</summary>
    public static int KbBrightness(IReadOnlyList<string> a)
    {
        if (a.Count < 1 || !TryByte(a, 0, 100, out byte bright, "Яркость", 100))
        {
            Log.Error("Использование: --kb-brightness <0-100>");
            return 1;
        }

        try
        {
            using var gaming = AcerGaming.Open();
            new AcerLighting(gaming).SetBrightness(bright);
            Log.Ok($"Яркость подсветки: {bright}");
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    /// <summary>--rev: проверить «врум-врум» без перезагрузки.</summary>
    public static int Rev()
    {
        try
        {
            using var gaming = AcerGaming.Open();
            bool played = gaming.RevEngine(CancellationToken.None);
            if (played)
                Log.Ok("Готово, вентиляторы в Auto.");
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    /// <summary>--kb-bench: измерить, сколько реально занимает запись цвета одной зоны (предел скорости анимаций).</summary>
    public static int KbBench()
    {
        try
        {
            using var gaming = AcerGaming.Open();
            var lighting = new AcerLighting(gaming);
            lighting.PrepareForAnimation();

            Log.Line("Измеряю запись цвета зоны (40 записей по очереди в 4 зоны)…");
            var times = new List<double>();
            for (int i = 0; i < 40; i++)
            {
                byte v = (byte)(i % 2 == 0 ? 90 : 20);
                long t0 = Stopwatch.GetTimestamp();
                lighting.WriteZone(i % 4, v, v, v);
                times.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
            }

            times.Sort();
            double avg = times.Average();
            double median = times[times.Count / 2];
            double p95 = times[(int)(times.Count * 0.95)];
            Log.Line($"  одна зона: среднее {avg:0.0} мс, медиана {median:0.0} мс, 95-й процентиль {p95:0.0} мс, максимум {times[^1]:0.0} мс");
            Log.Line($"  кадр из 4 зон: около {avg * 4:0} мс (≈ {1000 / Math.Max(1, avg * 4):0} кадров/с)");
            Log.Line($"  для «Волны от нажатия» разумный step ≥ {Math.Ceiling(avg * 3.2)} мс (автоподстройка включена по умолчанию)");
            Log.Warn("Цвета зон после замера изменены — верните свой: --kb-static all R G B (или переключите профиль).");
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }

    /// <summary>Печатает сырые данные WMI-событий (чтобы убедиться, что кнопка видна). Выход — Ctrl+C.</summary>
    public static int Events(string? eventClass)
    {
        try
        {
            using var done = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };

            using var listener = ModeKeyListener.Start(eventClass);
            listener.KeyEvent += (function, key, raw) =>
                Log.Line($"  событие: function=0x{function:X2} key=0x{key:X2} raw={BitConverter.ToString(raw)}");

            Log.Ok($"Слушаю WMI-класс {listener.EventClass}. Нажимайте кнопку режима. Ctrl+C — выход.");
            done.Wait();
            return 0;
        }
        catch (AcerWmiException ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    }
}
