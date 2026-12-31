namespace PredatorGuard.Hardware;

internal enum LimitResult { Ok, Locked, Failed }

/// <summary>
/// Запись PL1/PL2 в MSR 0x610 БЕЗ бита LOCK (режим --no-lock): лимиты можно менять на ходу, без перезагрузки.
/// Цена — их может изменить и другая программа, поэтому демон их перепроверяет.
/// </summary>
internal sealed class PackageLimits(IntelMsr msr)
{
    /// <summary>PL1 с окном 8 с (вступает в силу за секунды, а не за полторы минуты) и мгновенный PL2.</summary>
    public static ulong Encode(int pl1Watts, int pl2Watts)
    {
        uint pl1 = 0x001B_8000u | (uint)(pl1Watts * 8);   // enable, clamp, Y = 13, Z = 0 → 8 с
        uint pl2 = 0x0042_8000u | (uint)(pl2Watts * 8);   // enable, Y = 1, Z = 1 → 2,4 мс
        return ((ulong)pl2 << 32) | pl1;
    }

    public bool IsLocked => msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong raw) && PowerLimit.IsLocked(raw);

    public bool Matches(ulong expected) =>
        msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong raw) && PowerLimit.Matches(raw, expected);

    public LimitResult Write(ulong value)
    {
        value &= ~PowerLimit.LockBit;
        if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong current))
            return LimitResult.Failed;
        if (PowerLimit.Matches(current, value))
            return LimitResult.Ok;
        if (PowerLimit.IsLocked(current))
            return LimitResult.Locked;
        return msr.TryWrite(IntelMsr.MSR_PKG_POWER_LIMIT, value, out _) && Matches(value) ? LimitResult.Ok : LimitResult.Failed;
    }
}
