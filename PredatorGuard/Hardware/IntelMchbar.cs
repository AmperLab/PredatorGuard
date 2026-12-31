namespace PredatorGuard.Hardware;

/// <summary>
/// Чтение второй копии лимита мощности — MCHBAR + 0x59A0 (MMIO). Процессор соблюдает меньший из лимитов MSR 0x610 и MMIO,
/// поэтому по одному MSR реальный лимит не виден.
///
/// Подписанный модуль PawnIO IntelMCHBAR.bin (релиз namazso/PawnIO.Modules, LGPL-2.1) вшит в exe; файл рядом с exe,
/// если он есть, имеет приоритет. Модуль только читает. Если он не загрузился, столбец MMIO в --diag пуст.
/// </summary>
public sealed class IntelMchbar : IDisposable
{
    private const string ResourceName = "PredatorGuard.IntelMCHBAR.bin";
    private const string ExternalModuleFile = "IntelMCHBAR.bin";
    private const ulong PackageRaplLimit = 0x59A0;

    private readonly PawnIoModule _module;

    private IntelMchbar(PawnIoModule module) => _module = module;

    /// <summary>null — модуль не найден или не загрузился (причина — в <paramref name="reason"/>).</summary>
    public static IntelMchbar? TryOpen(out string reason)
    {
        try
        {
            reason = "";
            return new IntelMchbar(PawnIoModule.Load(LoadModuleBlob()));
        }
        catch (Exception ex) when (ex is PawnIoException or IOException or UnauthorizedAccessException)
        {
            reason = ex.Message;
            return null;
        }
    }

    private static byte[] LoadModuleBlob()
    {
        // 1) Файл рядом с exe — позволяет обновить модуль без пересборки
        string external = Path.Combine(AppContext.BaseDirectory, ExternalModuleFile);
        if (File.Exists(external))
            return File.ReadAllBytes(external);

        // 2) Вшитый в exe ресурс
        using var stream = typeof(IntelMchbar).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new PawnIoException($"Модуль {ResourceName} не найден ни рядом с exe, ни в ресурсах.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public bool TryReadPowerLimit(out ulong value)
    {
        Span<ulong> input = stackalloc ulong[1];
        Span<ulong> output = stackalloc ulong[1];
        input[0] = PackageRaplLimit;
        int error = _module.Execute("ioctl_read_qword", input, output, out int count);
        value = error == 0 && count >= 1 ? output[0] : 0;
        return error == 0 && count >= 1;
    }

    public void Dispose() => _module.Dispose();
}
