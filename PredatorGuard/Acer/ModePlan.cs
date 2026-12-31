using PredatorGuard.Shared;

namespace PredatorGuard.Acer;

/// <summary>
/// Настройки процессора в Windows (EPP и потолок частоты) для каждого режима прошивки Acer.
///
/// Раньше схема питания бралась только из ключа -p и не зависела от режима: в «Тихом» оставались EPP 0 и 5,4 ГГц,
/// и любая фоновая задача разгоняла ядра до максимума (скачки температуры в простое).
///
/// Профиль из -p — верхняя граница: режим может только смягчить его.
/// Свои значения — settings.json, Profiles → режим → CpuEppPercent / CpuMaxMhz (null — взять отсюда).
/// </summary>
internal static class ModePlan
{
    // Значения подобраны как отправная точка, это не заводские данные Acer.
    private static (byte Epp, byte MaxRatio) Defaults(ThermalProfile mode) => mode switch
    {
        ThermalProfile.Turbo => (0, 54),
        ThermalProfile.Performance => (84, 52),   // 33 %
        ThermalProfile.Balanced => (128, 45),     // 50 %
        ThermalProfile.Quiet => (178, 35),        // 70 %
        ThermalProfile.Eco => (200, 25),          // 78 %
        _ => (128, 45),
    };

    /// <summary>
    /// Длительный лимит PL1, который прошивка/DTT ставит для режима на PHN16-72 (копия лимита в MMIO, не MSR 0x610).
    /// Источники: README aishend/predator-sense (55/85/95/115), отчёт PreySense #187 (Performance = 95).
    /// Для Eco на этой модели данных нет.
    /// </summary>
    public static int? FirmwarePl1Watts(ThermalProfile mode) => mode switch
    {
        ThermalProfile.Quiet => 55,
        ThermalProfile.Balanced => 85,
        ThermalProfile.Performance => 95,
        ThermalProfile.Turbo => 115,
        _ => null,
    };

    /// <summary>
    /// Нижняя граница PL1 режима из таблиц прошивки PHN16-72 (V1.20). На этих значениях CPU стоит, когда прошивка
    /// ограничивает его по своим причинам; совпало с замерами 25/35/45/59 Вт.
    /// </summary>
    public static int? FirmwareMinWatts(ThermalProfile mode) => mode switch
    {
        ThermalProfile.Quiet => 25,
        ThermalProfile.Balanced => 35,
        ThermalProfile.Performance => 45,
        ThermalProfile.Turbo => 60,
        _ => null,
    };

    /// <summary>Режим Acer, который соответствует профилю мощности из -p.</summary>
    public static ThermalProfile ModeFor(PowerProfile profile) => profile.Name switch
    {
        "Balanced" => ThermalProfile.Balanced,
        "Battery" => ThermalProfile.Quiet,
        _ => ThermalProfile.Performance,
    };

    /// <summary>PL1/PL2 остаются от <paramref name="baseline"/>, меняются только EPP и потолок частоты.</summary>
    public static PowerProfile For(ThermalProfile mode, PowerProfile baseline, ProfileConfig? cfg = null)
    {
        var (epp, ratio) = Defaults(mode);

        epp = cfg?.CpuEppPercent is { } percent
            ? (byte)Math.Round(percent * 255 / 100.0)
            : Math.Max(epp, baseline.EPP);

        ratio = cfg?.CpuMaxMhz is { } mhz
            ? (byte)(mhz / 100)                                            // 0 — без ограничения
            : (byte)Math.Min(ratio, baseline.MaxFrequencyMHz / 100);

        return baseline with { EPP = epp, MaxRatio = ratio, TurboMaxRatio = 0 };
    }
}
