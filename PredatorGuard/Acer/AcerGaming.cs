namespace PredatorGuard.Acer;

public enum ThermalProfile : byte
{
    Quiet = 0x00,
    Balanced = 0x01,
    Performance = 0x04,
    /// <summary>В PredatorSense это «Turbo»; в драйвере Linux на нём же включается разгон (OC). Здесь по умолчанию запрещён.</summary>
    Turbo = 0x05,
    Eco = 0x06,
}

public enum FanMode : byte { Auto = 1, Turbo = 2, Custom = 3 }

/// <summary>Идентификаторы для get/set скорости вентилятора.</summary>
public enum FanId : byte { Cpu = 0x01, Gpu = 0x04 }

/// <summary>
/// Типизированный слой над AcerGamingFunction. Номера методов, маски и значения — из драйвера Linux acer-wmi
/// (drivers/platform/x86/acer-wmi.c); для PHN16-72 в нём заданы cpu_fans=1, gpu_fans=1, platform_profile, pwm.
/// </summary>
public sealed class AcerGaming : IDisposable
{
    private const int MethodGetSysInfo = 5;
    private const int MethodSetFanBehavior = 14;
    private const int MethodGetFanBehavior = 15;
    private const int MethodSetFanSpeed = 16;
    private const int MethodGetFanSpeed = 17;
    private const int MethodSetMisc = 22;
    private const int MethodGetMisc = 23;

    private const byte MiscPlatformProfile = 0x0B;

    private const ulong FanBitmapCpu = 1UL << 0;
    private const ulong FanBitmapGpu = 1UL << 3;

    public const byte SensorCpuTemp = 0x01;
    public const byte SensorCpuFan = 0x02;
    public const byte SensorGpuFan = 0x06;
    public const byte SensorGpuTemp = 0x0A;

    /// <summary>Ниже этого процента вручную вентилятор не опускаем (защита от перегрева).</summary>
    public const int MinSafeFanPercent = 25;

    private readonly AcerWmi _wmi;

    private AcerGaming(AcerWmi wmi) => _wmi = wmi;

    public static AcerGaming Open() => new(AcerWmi.Open());

    public AcerWmi Wmi => _wmi;

    // ── Профиль охлаждения/питания (Quiet … Eco) ─────────────────────────────

    public byte GetProfileRaw()
    {
        ulong r = _wmi.Call(MethodGetMisc, MiscPlatformProfile, inputWidth: 4);
        CheckStatus(r, "GetMiscSetting(profile)");
        return (byte)((r >> 8) & 0xFF);
    }

    public ThermalProfile GetProfile()
    {
        byte raw = GetProfileRaw();
        if (!Enum.IsDefined(typeof(ThermalProfile), raw))
            throw new AcerWmiException($"Неизвестный код профиля: 0x{raw:X2}");
        return (ThermalProfile)raw;
    }

    /// <summary>Установить режим и перечитать его: прошивка может ответить «успешно», но оставить прежний.</summary>
    /// <returns>Режим, который действует на самом деле.</returns>
    public ThermalProfile SetProfile(ThermalProfile profile, bool allowTurbo = false)
    {
        if (profile == ThermalProfile.Turbo && !allowTurbo)
            throw new AcerWmiException("Профиль Turbo заблокирован (в PredatorSense он включает разгон). Разрешить: --allow-turbo.");

        ulong input = MiscPlatformProfile | ((ulong)(byte)profile << 8);
        ThermalProfile actual = profile;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            ulong r = _wmi.Call(MethodSetMisc, input, inputWidth: 8);
            CheckStatus(r, "SetMiscSetting(profile)");

            Thread.Sleep(100);
            actual = GetProfile();
            if (actual == profile)
                return actual;
        }

        Log.Warn($"Прошивка не приняла режим {profile}: действует {actual} (от батареи часть режимов недоступна).");
        return actual;
    }

    private static readonly ThermalProfile[] CycleOrder =
        [ThermalProfile.Eco, ThermalProfile.Quiet, ThermalProfile.Balanced, ThermalProfile.Performance];

    /// <summary>Следующий профиль по кругу: Eco → Quiet → Balanced → Performance (→ Turbo, если разрешён) → Eco.</summary>
    public static ThermalProfile NextInCycle(ThermalProfile current, bool allowTurbo)
    {
        ThermalProfile[] order = allowTurbo ? [.. CycleOrder, ThermalProfile.Turbo] : CycleOrder;
        int i = Array.IndexOf(order, current);
        return i < 0 ? ThermalProfile.Balanced : order[(i + 1) % order.Length];
    }

    // ── Вентиляторы ──────────────────────────────────────────────────────────

    public FanMode GetFanMode(FanId fan)
    {
        ulong bitmap = fan == FanId.Cpu ? FanBitmapCpu : FanBitmapGpu;
        ulong r = _wmi.Call(MethodGetFanBehavior, bitmap, inputWidth: 4);
        CheckStatus(r, "GetFanBehavior");

        int mode = fan == FanId.Cpu ? (int)((r >> 8) & 0x3) : (int)((r >> 14) & 0x3);
        if (mode is < 1 or > 3)
            throw new AcerWmiException($"Неизвестный режим вентилятора: {mode}");
        return (FanMode)mode;
    }

    public void SetFanMode(FanMode mode, bool cpu = true, bool gpu = true)
    {
        ulong input = 0;
        if (cpu) input |= FanBitmapCpu | ((ulong)mode << 16);
        if (gpu) input |= FanBitmapGpu | ((ulong)mode << 22);

        ulong r = _wmi.Call(MethodSetFanBehavior, input, inputWidth: 8);
        CheckStatus(r, "SetFanBehavior");
    }

    public int GetFanSpeedPercent(FanId fan)
    {
        ulong r = _wmi.Call(MethodGetFanSpeed, (ulong)fan, inputWidth: 4);
        CheckStatus(r, "GetFanSpeed");
        return (int)((r >> 8) & 0xFF);
    }

    /// <summary>Установить скорость (0–100 %). По данным Linux-драйвера, это само переводит вентилятор в ручной режим.</summary>
    public void SetFanSpeedPercent(FanId fan, int percent, bool allowLow = false)
    {
        if (percent is < 0 or > 100)
            throw new AcerWmiException("Скорость вентилятора: 0–100 %.");
        if (!allowLow && percent < MinSafeFanPercent)
            throw new AcerWmiException($"Меньше {MinSafeFanPercent} % вручную не ставлю (перегрев). Обойти: --allow-low-fan.");

        ulong input = (ulong)fan | ((ulong)percent << 8);
        ulong r = _wmi.Call(MethodSetFanSpeed, input, inputWidth: 8);

        switch (r & 0xFF)
        {
            case 0: return;
            case 1: throw new AcerWmiException($"Вентилятор {fan} не найден.");
            case 2: throw new AcerWmiException($"Значение {percent} % отклонено BIOS.");
            default: throw new AcerWmiException($"SetFanSpeed: код состояния 0x{r & 0xFF:X}");
        }
    }

    // ── «Врум-врум» при старте ───────────────────────────────────────────────

    /// <summary>
    /// Короткий «звук двигателя»: 50 % → 100 % → 50 % → 100 % → авто. Вентиляторы набирают обороты не мгновенно,
    /// поэтому паузы подобраны так, чтобы слышен был именно «врум-врум». Не запускается, если уже тепло.
    /// В любом случае (ошибка, отмена) вентиляторы возвращаются в Auto.
    /// </summary>
    /// <returns>true — спектакль состоялся.</returns>
    public bool RevEngine(CancellationToken token, int maxTempC = 70)
    {
        int? cpuTemp = ReadSensor(SensorCpuTemp);
        int? gpuTemp = ReadSensor(SensorGpuTemp);
        if ((cpuTemp ?? 0) > maxTempC || (gpuTemp ?? 0) > maxTempC)
        {
            Log.Info($"«Врум» пропущен: уже тепло (CPU {cpuTemp} °C, GPU {gpuTemp} °C).");
            return false;
        }

        bool custom = false;
        try
        {
            Log.Info("Врум-врум!");
            SetBoth(50);
            SetFanMode(FanMode.Custom);
            custom = true;

            if (token.WaitHandle.WaitOne(400)) return false;
            SetBoth(100);
            if (token.WaitHandle.WaitOne(700)) return false;
            SetBoth(50);
            if (token.WaitHandle.WaitOne(450)) return false;
            SetBoth(100);
            if (token.WaitHandle.WaitOne(900)) return false;
            return true;
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"«Врум» прерван: {ex.Message}");
            return false;
        }
        finally
        {
            if (custom)
                RestoreAuto();
        }
    }

    private void SetBoth(int percent)
    {
        SetFanSpeedPercent(FanId.Cpu, percent);
        SetFanSpeedPercent(FanId.Gpu, percent);
    }

    /// <summary>Вернуть автоматический режим; несколько попыток, потому что оставить ручной режим нельзя.</summary>
    private void RestoreAuto()
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                SetFanMode(FanMode.Auto);
                return;
            }
            catch (AcerWmiException ex)
            {
                Log.Warn($"Возврат вентиляторов в Auto (попытка {attempt}/3): {ex.Message}");
                Thread.Sleep(200);
            }
        }
        Log.Error("Вентиляторы могли остаться в ручном режиме! Выполните: PredatorGuard.exe --fan auto");
    }

    // ── Датчики ──────────────────────────────────────────────────────────────

    /// <summary>Показание датчика (°C для температур, RPM для вентиляторов) или null, если датчик не поддерживается.</summary>
    public int? ReadSensor(byte sensorId)
    {
        ulong cmd = 0x0001UL | ((ulong)sensorId << 8);
        ulong r = _wmi.Call(MethodGetSysInfo, cmd, inputWidth: 8);
        if ((r & 0xFF) != 0)
            return null;
        return (int)((r >> 8) & 0xFFFF);
    }

    /// <summary>Битовая маска поддерживаемых датчиков (биты 39:24 ответа).</summary>
    public ushort SupportedSensors()
    {
        ulong r = _wmi.Call(MethodGetSysInfo, 0, inputWidth: 8);
        CheckStatus(r, "GetSysInfo(supported)");
        return (ushort)((r >> 24) & 0xFFFF);
    }

    private static void CheckStatus(ulong result, string op)
    {
        if ((result & 0xFF) != 0)
            throw new AcerWmiException($"{op}: код состояния 0x{result & 0xFF:X}");
    }

    public void Dispose() => _wmi.Dispose();
}
