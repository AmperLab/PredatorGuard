using System.Collections.Frozen;

namespace PredatorGuard;

/// <summary>
/// Профиль питания. Значения PL1/PL2 скопированы 1-в-1 из оригинального PredatorGuard
/// (снятые с рабочего конфига ThrottleStop для i9-14900HX на PHN16-72).
/// </summary>
/// <param name="Name">Имя профиля</param>
/// <param name="PL1Raw">MSR 0x610 биты 31:0 — PL1: мощность (14:0, в единицах RAPL = 1/8 Вт), enable (15), clamp (16), окно Y=21:17 Z=23:22</param>
/// <param name="PL2Raw">MSR 0x610 биты 63:32 — PL2, тот же формат</param>
/// <param name="MaxRatio">Максимальный множитель Speed Shift (54 = 5.4 ГГц)</param>
/// <param name="MinRatio">Минимальный множитель Speed Shift (4 = 400 МГц)</param>
/// <param name="EPP">Energy Performance Preference: 0 = макс. производительность, 128 = баланс, 255 = макс. экономия</param>
/// <param name="TurboMaxRatio">Потолок турбо (54 = 5.4 ГГц, 0 = сток)</param>
public sealed record PowerProfile(
    string Name,
    uint PL1Raw,
    uint PL2Raw,
    byte MaxRatio,
    byte MinRatio,
    byte EPP,
    byte TurboMaxRatio = 0)
{
    /// <summary>Единица мощности, под которую закодированы PL1Raw/PL2Raw (2^-3 Вт = 1/8 Вт).</summary>
    public const int ExpectedPowerUnitExponent = 3;

    /// <summary>PL1=115W, PL2=157W, EPP=0, 5.4 ГГц, турбо ограничено 5.4 ГГц (сток 5.8)</summary>
    public static readonly PowerProfile Performance = new("Performance",
        PL1Raw: 0x00638398, PL2Raw: 0x004384E8, MaxRatio: 54, MinRatio: 4, EPP: 0, TurboMaxRatio: 54);

    /// <summary>PL1=55W, PL2=157W, EPP=0, 5.4 ГГц, турбо ограничено 5.4 ГГц</summary>
    public static readonly PowerProfile Game = new("Game",
        PL1Raw: 0x00DF81B8, PL2Raw: 0x004284E8, MaxRatio: 54, MinRatio: 4, EPP: 0, TurboMaxRatio: 54);

    /// <summary>
    /// PL1=75W (окно 8 с), PL2=90W, остальное как Performance. Для ноутбуков, где охлаждение не держит 95 Вт
    /// и процессор под долгой нагрузкой упирается в 100 °C. Окно короткое нарочно: с обычными 56 с лимит вступает
    /// в силу только через полторы минуты. Значения свои, не из оригинала.
    /// </summary>
    public static readonly PowerProfile Cool = new("Cool",
        PL1Raw: 0x001B8258, PL2Raw: 0x004282D0, MaxRatio: 54, MinRatio: 4, EPP: 0, TurboMaxRatio: 54);

    /// <summary>PL1=35W, PL2=55W, EPP=128, 3.0 ГГц</summary>
    public static readonly PowerProfile Balanced = new("Balanced",
        PL1Raw: 0x00DF8118, PL2Raw: 0x004281B8, MaxRatio: 30, MinRatio: 4, EPP: 128);

    /// <summary>PL1=35W, PL2=55W, EPP=200, 2.0 ГГц</summary>
    public static readonly PowerProfile Battery = new("Battery",
        PL1Raw: 0x00DF8118, PL2Raw: 0x004281B8, MaxRatio: 20, MinRatio: 4, EPP: 200);

    public static FrozenDictionary<string, PowerProfile> All { get; } =
        new Dictionary<string, PowerProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["performance"] = Performance,
            ["cool"] = Cool,
            ["game"] = Game,
            ["balanced"] = Balanced,
            ["battery"] = Battery,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static PowerProfile? GetByName(string name) => All.GetValueOrDefault(name);

    public double PL1Watts => (PL1Raw & 0x7FFF) / 8.0;
    public double PL2Watts => (PL2Raw & 0x7FFF) / 8.0;

    /// <summary>Итоговый потолок частоты (МГц): min(MaxRatio, TurboMaxRatio) × 100.</summary>
    public uint MaxFrequencyMHz =>
        (uint)(TurboMaxRatio > 0 ? Math.Min(MaxRatio, TurboMaxRatio) : MaxRatio) * 100u;

    /// <summary>EPP в процентах для схемы электропитания Windows (Windows пишет в HWP: EPP = % × 255 / 100).</summary>
    public uint EppPercent => (uint)Math.Round(EPP * 100.0 / 255.0);

    /// <summary>
    /// Минимальное состояние процессора, %. MinRatio = 4 в оригинале — это «самый низкий множитель»;
    /// Windows при 5 % сама опускает HWP minimum до Lowest Performance процессора.
    /// </summary>
    public uint MinStatePercent => 5;

    /// <summary>Полное 64-битное значение MSR 0x610 с битом LOCK (63).</summary>
    public ulong BuildLockedPowerLimit() => ((ulong)PL2Raw << 32) | PL1Raw | PowerLimit.LockBit;
}

/// <summary>Разбор MSR 0x606 (RAPL_POWER_UNIT) и 0x610 (PKG_POWER_LIMIT).</summary>
public readonly record struct RaplUnits(int PowerExponent, int EnergyExponent, int TimeExponent)
{
    public static RaplUnits FromMsr(ulong v) =>
        new((int)(v & 0xF), (int)((v >> 8) & 0x1F), (int)((v >> 16) & 0xF));

    public static RaplUnits Default => new(3, 14, 10);

    public double PowerUnit => 1.0 / (1L << PowerExponent);
    public double EnergyUnit => 1.0 / (1L << EnergyExponent);
    public double TimeUnit => 1.0 / (1L << TimeExponent);
}

public static class PowerLimit
{
    public const ulong LockBit = 1UL << 63;

    /// <summary>Поля мощности/enable/clamp/окна обоих лимитов — то, что сравниваем при проверке.</summary>
    public const ulong CompareMask = 0x00FF_FFFF_00FF_FFFFUL;

    public static bool IsLocked(ulong msr610) => (msr610 & LockBit) != 0;

    public static bool Matches(ulong actual, ulong expected) => (actual & CompareMask) == (expected & CompareMask);

    public static string Describe(uint half, RaplUnits u)
    {
        double watts = (half & 0x7FFF) * u.PowerUnit;
        bool enabled = (half & (1u << 15)) != 0;
        bool clamp = (half & (1u << 16)) != 0;
        int y = (int)((half >> 17) & 0x1F);
        int z = (int)((half >> 22) & 0x3);
        double tau = Math.Pow(2, y) * (1 + z / 4.0) * u.TimeUnit;
        return $"{watts,6:F1} W  {(enabled ? "[enabled]" : "[disabled]")}{(clamp ? " [clamp]" : "")}  окно ≈ {tau:0.###} с";
    }
}
