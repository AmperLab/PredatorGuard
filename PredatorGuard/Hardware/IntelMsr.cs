namespace PredatorGuard.Hardware;

/// <summary>
/// Доступ к MSR через официальный подписанный модуль PawnIO «IntelMSR».
///
/// Белый список модуля (см. Modules/IntelMSR.p.txt):
///   чтение: 0x610, 0x611, 0x614, 0x606, 0x1AD, 0x198, 0x1A2, 0x1B1, 0xCE и др.
///   запись: 0x610 (PKG_POWER_LIMIT), 0x601, 0x150, 0x607/0x608, 0x1A4
/// Запись в 0x770/0x774 (HWP) и 0x1AD модулем запрещена — поэтому Speed Shift
/// и ограничение частоты делаются штатно через схему электропитания Windows (см. PowerPlan).
/// </summary>
public sealed class IntelMsr : IDisposable
{
    public const uint MSR_PLATFORM_INFO = 0xCE;
    public const uint IA32_PERF_STATUS = 0x198;
    public const uint IA32_THERM_STATUS = 0x19C;
    public const uint IA32_TEMPERATURE_TARGET = 0x1A2;
    public const uint IA32_PACKAGE_THERM_STATUS = 0x1B1;
    public const uint MSR_TURBO_RATIO_LIMIT = 0x1AD;
    public const uint MSR_RAPL_POWER_UNIT = 0x606;
    public const uint MSR_PKG_POWER_LIMIT = 0x610;
    public const uint MSR_PKG_ENERGY_STATUS = 0x611;
    public const uint MSR_PKG_POWER_INFO = 0x614;
    public const uint MSR_PP0_POWER_LIMIT = 0x638;
    public const uint MSR_VR_CURRENT_CONFIG = 0x601;

    private const string ResourceName = "PredatorGuard.IntelMSR.bin";
    private const string ExternalModuleFile = "IntelMSR.bin";

    private readonly PawnIoModule _module;

    private IntelMsr(PawnIoModule module) => _module = module;

    /// <summary>Откуда был загружен модуль (для --status).</summary>
    public string ModuleSource { get; private init; } = "";

    public static IntelMsr Open()
    {
        var (blob, source) = LoadModuleBlob();
        return new IntelMsr(PawnIoModule.Load(blob)) { ModuleSource = source };
    }

    public bool TryRead(uint msr, out ulong value) => TryRead(msr, out value, out _);

    public bool TryRead(uint msr, out ulong value, out int error)
    {
        Span<ulong> input = stackalloc ulong[1];
        Span<ulong> output = stackalloc ulong[1];
        input[0] = msr;
        error = _module.Execute("ioctl_read_msr", input, output, out int count);
        value = error == 0 && count >= 1 ? output[0] : 0;
        return error == 0 && count >= 1;
    }

    public bool TryWrite(uint msr, ulong value, out int error)
    {
        Span<ulong> input = stackalloc ulong[2];
        input[0] = msr;
        input[1] = value;
        error = _module.Execute("ioctl_write_msr", input, Span<ulong>.Empty, out _);
        return error == 0;
    }

    private static (byte[] Blob, string Source) LoadModuleBlob()
    {
        // 1) Файл рядом с exe — позволяет обновить модуль без пересборки
        string external = Path.Combine(AppContext.BaseDirectory, ExternalModuleFile);
        if (File.Exists(external))
            return (File.ReadAllBytes(external), external);

        // 2) Вшитый в exe ресурс
        using var stream = typeof(IntelMsr).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new PawnIoException($"Модуль {ResourceName} не найден ни рядом с exe, ни в ресурсах.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return (ms.ToArray(), "embedded");
    }

    public void Dispose() => _module.Dispose();
}
