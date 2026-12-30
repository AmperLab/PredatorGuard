using System.ComponentModel;
using System.Text;
using PredatorGuard.Native;

namespace PredatorGuard.Power;

/// <summary>
/// Управление Speed Shift (HWP) и потолком частоты через схему электропитания Windows.
///
/// Оригинал писал MSR 0x774 (IA32_HWP_REQUEST) напрямую, но intelppm.sys сам переписывает
/// этот регистр при каждой смене схемы/режима, т.е. прямая запись всё равно не держалась.
/// Штатный путь: задать в схеме EPP, мин./макс. состояние и макс. частоту — и Windows сама
/// выставит HWP_REQUEST на всех логических процессорах обоих классов ядер (P и E).
/// Ограничение частоты (PROCFREQMAX) заменяет запись в MSR 0x1AD.
/// </summary>
public static class PowerPlan
{
    /// <summary>Фиксированный GUID собственной схемы «PredatorGuard».</summary>
    public static readonly Guid OwnScheme = new("6e3f7a52-8b1d-4c9e-9f3a-50a7d8c2b1e4");
    public const string OwnSchemeName = "PredatorGuard";

    public static readonly Guid BalancedScheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    public static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");

    // Без суффикса — класс эффективности 0 (E-ядра), «1» — класс 1 (P-ядра). Пишем одинаково в оба.
    public static readonly Guid PerfEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    public static readonly Guid PerfEpp1 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");
    public static readonly Guid ProcFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    public static readonly Guid ProcFreqMax1 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");
    public static readonly Guid ProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    public static readonly Guid ProcThrottleMax1 = new("bc5038f7-23e0-4960-96da-33abaf5935ed");
    public static readonly Guid ProcThrottleMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    public static readonly Guid ProcThrottleMin1 = new("893dee8e-2bef-41e0-89c6-b55d0929964d");

    public enum Target
    {
        /// <summary>Собственная схема «PredatorGuard» (копия «Сбалансированной»).</summary>
        OwnScheme,
        /// <summary>Не удалось создать свою — изменена текущая активная схема.</summary>
        ActiveScheme,
    }

    public sealed record Result(Target Target, Guid Scheme);

    /// <summary>Записать один и тот же профиль в AC и DC и активировать схему.</summary>
    public static Result Apply(PowerProfile profile) => Apply(profile, profile);

    /// <summary>
    /// Записать настройки: <paramref name="ac"/> — для питания от сети, <paramref name="dc"/> — для батареи.
    /// Переключение AC/DC делает сама Windows в момент отключения зарядки — без опроса и без нашего процесса.
    /// </summary>
    public static Result Apply(PowerProfile ac, PowerProfile dc)
    {
        Guid scheme;
        Target target;
        try
        {
            EnsureOwnScheme();
            scheme = OwnScheme;
            target = Target.OwnScheme;
        }
        catch (Win32Exception)
        {
            // Fallback (напр. политика запрещает новые схемы) — меняем активную
            scheme = GetActiveScheme();
            target = Target.ActiveScheme;
        }

        WriteAcDc(scheme, PerfEpp, ac.EppPercent, dc.EppPercent);
        WriteAcDc(scheme, PerfEpp1, ac.EppPercent, dc.EppPercent);
        WriteAcDc(scheme, ProcFreqMax, ac.MaxFrequencyMHz, dc.MaxFrequencyMHz);
        WriteAcDc(scheme, ProcFreqMax1, ac.MaxFrequencyMHz, dc.MaxFrequencyMHz);
        WriteAcDc(scheme, ProcThrottleMax, 100, 100);
        WriteAcDc(scheme, ProcThrottleMax1, 100, 100);
        WriteAcDc(scheme, ProcThrottleMin, ac.MinStatePercent, dc.MinStatePercent);
        WriteAcDc(scheme, ProcThrottleMin1, ac.MinStatePercent, dc.MinStatePercent);

        // Повторная активация применяет изменённые значения немедленно
        SetActiveScheme(scheme);
        return new Result(target, scheme);
    }

    /// <summary>Вернуть «Сбалансированную» и удалить схему PredatorGuard.</summary>
    public static unsafe void Restore()
    {
        if (GetActiveScheme() == OwnScheme)
            SetActiveScheme(BalancedScheme);

        if (SchemeExists(OwnScheme))
        {
            Guid g = OwnScheme;
            Check(PowrProf.PowerDeleteScheme(IntPtr.Zero, &g), "PowerDeleteScheme");
        }
    }

    public static unsafe Guid GetActiveScheme()
    {
        Check(PowrProf.PowerGetActiveScheme(IntPtr.Zero, out IntPtr p), "PowerGetActiveScheme");
        try
        {
            return *(Guid*)p;
        }
        finally
        {
            Kernel32.LocalFree(p);
        }
    }

    public static unsafe void SetActiveScheme(Guid scheme) =>
        Check(PowrProf.PowerSetActiveScheme(IntPtr.Zero, &scheme), "PowerSetActiveScheme");

    public static unsafe string? GetSchemeName(Guid scheme)
    {
        uint size = 0;
        if (PowrProf.PowerReadFriendlyName(IntPtr.Zero, &scheme, null, null, null, &size) != 0 || size == 0)
            return null;

        var buffer = new byte[size];
        fixed (byte* p = buffer)
        {
            if (PowrProf.PowerReadFriendlyName(IntPtr.Zero, &scheme, null, null, p, &size) != 0)
                return null;
        }
        return Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
    }

    public static bool SchemeExists(Guid scheme) => GetSchemeName(scheme) is not null;

    /// <summary>Прочитать значение (AC, DC); null — не задано в схеме.</summary>
    public static unsafe (uint? Ac, uint? Dc) Read(Guid scheme, Guid setting)
    {
        Guid sub = SubProcessor;
        uint ac = 0, dc = 0;
        uint? acv = PowrProf.PowerReadACValueIndex(IntPtr.Zero, &scheme, &sub, &setting, &ac) == 0 ? ac : null;
        uint? dcv = PowrProf.PowerReadDCValueIndex(IntPtr.Zero, &scheme, &sub, &setting, &dc) == 0 ? dc : null;
        return (acv, dcv);
    }

    private static unsafe void EnsureOwnScheme()
    {
        if (SchemeExists(OwnScheme))
            return;

        Guid source = SchemeExists(BalancedScheme) ? BalancedScheme : GetActiveScheme();

        // PowerDuplicateScheme использует GUID из *dest, если указатель не NULL (память — LocalAlloc)
        IntPtr dest = Kernel32.LocalAlloc(Kernel32.LPTR, (nuint)sizeof(Guid));
        if (dest == IntPtr.Zero)
            throw new Win32Exception(8, "LocalAlloc");
        try
        {
            *(Guid*)dest = OwnScheme;
            Check(PowrProf.PowerDuplicateScheme(IntPtr.Zero, &source, &dest), "PowerDuplicateScheme");
        }
        finally
        {
            Kernel32.LocalFree(dest);
        }

        Guid own = OwnScheme;
        byte[] name = Encoding.Unicode.GetBytes(OwnSchemeName + "\0");
        fixed (byte* p = name)
            Check(PowrProf.PowerWriteFriendlyName(IntPtr.Zero, &own, null, null, p, (uint)name.Length), "PowerWriteFriendlyName");
    }

    private static unsafe void WriteAcDc(Guid scheme, Guid setting, uint acValue, uint dcValue)
    {
        Guid sub = SubProcessor;
        Check(PowrProf.PowerWriteACValueIndex(IntPtr.Zero, &scheme, &sub, &setting, acValue), "PowerWriteACValueIndex");
        Check(PowrProf.PowerWriteDCValueIndex(IntPtr.Zero, &scheme, &sub, &setting, dcValue), "PowerWriteDCValueIndex");
    }

    private static void Check(uint result, string api)
    {
        if (result != 0)
            throw new Win32Exception((int)result, $"{api}: {new Win32Exception((int)result).Message}");
    }
}
