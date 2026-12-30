using System.Runtime.Intrinsics.X86;
using System.Text;

namespace PredatorGuard.Hardware;

/// <summary>Информация о CPU через инструкцию CPUID (драйвер не нужен).</summary>
public static class CpuInfo
{
    public static string Vendor { get; }
    public static string Brand { get; }
    public static bool IsIntel => Vendor == "GenuineIntel";

    /// <summary>CPUID.06H:EAX[7] — поддержка HWP (Speed Shift).</summary>
    public static bool HwpSupported { get; }

    /// <summary>CPUID.06H:EAX[10] — поддержка HWP Energy Performance Preference.</summary>
    public static bool HwpEppSupported { get; }

    /// <summary>CPUID.07H:EDX[15] — гибридная архитектура (P + E ядра).</summary>
    public static bool IsHybrid { get; }

    /// <summary>Профили откалиброваны под Raptor Lake HX (PHN16-72: i9-14900HX / i7-14700HX / i7-14650HX).</summary>
    public static bool IsRaptorLakeHx => IsIntel && Brand.Contains("HX", StringComparison.OrdinalIgnoreCase)
                                         && (Brand.Contains("-14", StringComparison.Ordinal) || Brand.Contains("-13", StringComparison.Ordinal));

    public static bool Is14900Hx => Brand.Contains("14900HX", StringComparison.OrdinalIgnoreCase);

    static CpuInfo()
    {
        if (!X86Base.IsSupported)
        {
            Vendor = "unknown";
            Brand = "unknown";
            return;
        }

        var (_, ebx, ecx, edx) = X86Base.CpuId(0, 0);
        Vendor = Ascii(ebx, edx, ecx);

        var sb = new StringBuilder(48);
        var (maxExt, _, _, _) = X86Base.CpuId(unchecked((int)0x80000000), 0);
        if ((uint)maxExt >= 0x80000004)
        {
            for (uint leaf = 0x80000002; leaf <= 0x80000004; leaf++)
            {
                var (a, b, c, d) = X86Base.CpuId(unchecked((int)leaf), 0);
                sb.Append(Ascii(a, b, c, d));
            }
        }
        Brand = sb.ToString().Replace("\0", "").Trim();

        var (eax6, _, _, _) = X86Base.CpuId(6, 0);
        HwpSupported = (eax6 & (1 << 7)) != 0;
        HwpEppSupported = (eax6 & (1 << 10)) != 0;

        var (_, _, _, edx7) = X86Base.CpuId(7, 0);
        IsHybrid = (edx7 & (1 << 15)) != 0;
    }

    private static string Ascii(params int[] regs)
    {
        var bytes = new byte[regs.Length * 4];
        for (int i = 0; i < regs.Length; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), regs[i]);
        return Encoding.ASCII.GetString(bytes);
    }
}
