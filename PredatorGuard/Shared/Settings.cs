using System;
using System.Collections.Generic;
using System.Linq;

namespace PredatorGuard.Shared;

public static class ProfileNames
{
    public static readonly string[] All = ["Eco", "Quiet", "Balanced", "Performance", "Turbo"];

    public static string Title(string name) => name switch
    {
        "Eco" => "Эко",
        "Quiet" => "Тихий",
        "Balanced" => "Сбалансированный",
        "Performance" => "Производительный",
        "Turbo" => "Турбо",
        _ => name,
    };
}

public sealed class CurvePoint
{
    public int Temp { get; set; }
    public int Percent { get; set; }

    public CurvePoint() { }
    public CurvePoint(int temp, int percent) { Temp = temp; Percent = percent; }
}

public sealed class LightingConfig
{
    /// <summary>Применять подсветку при включении этого профиля.</summary>
    public bool Enabled { get; set; }
    /// <summary>Static, Breath, Neon, Wave, Shifting, Zoom, Animation (анимация из кода)</summary>
    public string Mode { get; set; } = "Static";
    public int Brightness { get; set; } = 100;
    public int Speed { get; set; } = 4;
    public int Direction { get; set; } = 1;
    public string[] Zones { get; set; } = ["#FFFFFF", "#FFFFFF", "#FFFFFF", "#FFFFFF"];
    public string EffectColor { get; set; } = "#00FFFF";
    /// <summary>Для Mode = Animation: имя класса-анимации (KeyboardAnimation.Name).</summary>
    public string Animation { get; set; } = "";
    /// <summary>Для Mode = Animation: параметры, переопределяющие значения по умолчанию анимации.</summary>
    public Dictionary<string, string> AnimationParams { get; set; } = new();

    internal static bool IsHex(string? s) =>
        s is { Length: 7 } && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);

    public void Normalize()
    {
        if (Mode is not ("Static" or "Breath" or "Neon" or "Wave" or "Shifting" or "Zoom" or "Animation")) Mode = "Static";
        Animation ??= "";
        AnimationParams ??= new Dictionary<string, string>();
        Brightness = Math.Clamp(Brightness, 0, 100);
        Speed = Math.Clamp(Speed, 0, 9);
        Direction = Math.Clamp(Direction, 1, 2);

        var zones = new string[4];
        for (int i = 0; i < 4; i++)
            zones[i] = Zones is not null && i < Zones.Length && IsHex(Zones[i]) ? Zones[i].ToUpperInvariant() : "#FFFFFF";
        Zones = zones;

        if (!IsHex(EffectColor)) EffectColor = "#00FFFF";
        EffectColor = EffectColor.ToUpperInvariant();
    }
}

public sealed class FanConfig
{
    /// <summary>Auto, Turbo, Fixed, Curve</summary>
    public string Mode { get; set; } = "Auto";
    public int FixedCpu { get; set; } = 50;
    public int FixedGpu { get; set; } = 50;
    public List<CurvePoint> CpuCurve { get; set; } = DefaultCurve();
    public List<CurvePoint> GpuCurve { get; set; } = DefaultCurve();

    public static List<CurvePoint> DefaultCurve() =>
        [new CurvePoint(40, 30), new CurvePoint(55, 40), new CurvePoint(65, 55), new CurvePoint(75, 75), new CurvePoint(85, 100)];

    public void Normalize()
    {
        if (Mode is not ("Auto" or "Turbo" or "Fixed" or "Curve")) Mode = "Auto";
        FixedCpu = Math.Clamp(FixedCpu, 25, 100);
        FixedGpu = Math.Clamp(FixedGpu, 25, 100);
        CpuCurve = NormalizeCurve(CpuCurve);
        GpuCurve = NormalizeCurve(GpuCurve);
    }

    private static List<CurvePoint> NormalizeCurve(List<CurvePoint>? points)
    {
        var result = new List<CurvePoint>();
        foreach (var p in (points ?? []).OrderBy(p => p.Temp))
        {
            int temp = Math.Clamp(p.Temp, 30, 100);
            int pct = Math.Clamp(p.Percent, 25, 100);
            if (result.Count > 0 && result[^1].Temp >= temp)
                continue;
            result.Add(new CurvePoint(temp, pct));
        }
        return result.Count >= 2 ? result : DefaultCurve();
    }
}

/// <summary>Что получилось при автоподстройке и насколько это отстаёт от заводских значений.</summary>
public sealed class TuneResult
{
    public string When { get; set; } = "";
    public int Watts { get; set; }
    public int FactoryWatts { get; set; }
    public int Temp { get; set; }
    public int FanRpm { get; set; }
    /// <summary>0 — без ограничения.</summary>
    public int MaxMhz { get; set; }
    /// <summary>Скорость под полной нагрузкой в процентах от этого же процессора на заводской мощности.</summary>
    public double SpeedPercent { get; set; }
}

public sealed class ProfileConfig
{
    public LightingConfig Lighting { get; set; } = new();
    public FanConfig Fans { get; set; } = new();

    /// <summary>EPP Windows для этого режима от сети, % (0 — максимум производительности, 100 — экономия). null — по умолчанию.</summary>
    public int? CpuEppPercent { get; set; }
    /// <summary>Потолок частоты CPU для этого режима от сети, МГц (0 — без ограничения). null — по умолчанию.</summary>
    public int? CpuMaxMhz { get; set; }
    /// <summary>Длительная и кратковременная мощность CPU, Вт (только с --no-lock). null — заводские.</summary>
    public int? CpuPl1Watts { get; set; }
    public int? CpuPl2Watts { get; set; }
    /// <summary>Результат последней автоподстройки; null — не проводилась или сброшена.</summary>
    public TuneResult? Tune { get; set; }

    /// <summary>Настройки CPU меняет только демон: окно настроек держит старую копию и при сохранении затёрло бы их.</summary>
    public void CopyCpuFrom(ProfileConfig other)
    {
        CpuEppPercent = other.CpuEppPercent;
        CpuMaxMhz = other.CpuMaxMhz;
        CpuPl1Watts = other.CpuPl1Watts;
        CpuPl2Watts = other.CpuPl2Watts;
        Tune = other.Tune;
    }

    public void Normalize()
    {
        if (CpuEppPercent is { } epp) CpuEppPercent = Math.Clamp(epp, 0, 100);
        if (CpuMaxMhz is { } mhz && mhz != 0) CpuMaxMhz = Math.Clamp(mhz, 800, 6000);
        if (CpuPl1Watts is { } pl1) CpuPl1Watts = Math.Clamp(pl1, 15, 157);
        if (CpuPl2Watts is { } pl2) CpuPl2Watts = Math.Clamp(pl2, CpuPl1Watts ?? 15, 157);

        Lighting ??= new LightingConfig();
        Fans ??= new FanConfig();
        Lighting.Normalize();
        Fans.Normalize();
    }
}

public sealed class WidgetSettings
{
    public bool Enabled { get; set; }
    /// <summary>-1 — позиция по умолчанию (правый верхний угол).</summary>
    public double Left { get; set; } = -1;
    public double Top { get; set; } = -1;
    public double Scale { get; set; } = 1.0;
    /// <summary>Сквозное для мыши окно (нельзя перетащить, не мешает кликам).</summary>
    public bool Locked { get; set; }

    public bool ShowMode { get; set; } = true;
    public bool ShowCpu { get; set; } = true;
    public bool ShowGpu { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowVram { get; set; }
    public bool ShowFans { get; set; } = true;
    public bool ShowBattery { get; set; }

    /// <summary>Опрашивать NVML (загрузка/память GPU) при работе от батареи: может не давать видеокарте засыпать.</summary>
    public bool GpuStatsOnBattery { get; set; }

    public void Normalize()
    {
        Scale = Math.Clamp(Scale, 0.7, 2.0);
    }
}

public sealed class AppSettings
{
    /// <summary>Версия формата: по ней демон один раз дополняет старый файл (см. SettingsStore.Migrate).</summary>
    public int SettingsVersion { get; set; }
    /// <summary>Профиль Acer при питании от сети (null — не переключать).</summary>
    public string? AcProfile { get; set; }
    /// <summary>Профиль Acer при питании от батареи (null — не переключать).</summary>
    public string? DcProfile { get; set; }
    public bool ModeKeyEnabled { get; set; }
    public List<string> CycleProfiles { get; set; } = ["Eco", "Quiet", "Balanced", "Performance"];
    public bool AllowTurbo { get; set; }
    public bool StartupRev { get; set; }
    public bool ShowToast { get; set; } = true;
    public WidgetSettings Widget { get; set; } = new();
    /// <summary>
    /// Границы зон клавиатуры по горизонтали (в «клавишах» от левого края) для анимаций по нажатию:
    /// x &lt; B[0] → зона 1, B[0]..B[1] → зона 2, B[1]..B[2] → зона 3, дальше → зона 4. Подстройте под свою клавиатуру.
    /// </summary>
    public double[] KeyZoneBounds { get; set; } = [5.75, 11.5, 17.25];
    /// <summary>Подробный журнал анимаций в PredatorGuard.log: зона и задержка каждого нажатия, время записи кадров. Для отладки.</summary>
    public bool AnimationDebug { get; set; }
    public Dictionary<string, ProfileConfig> Profiles { get; set; } = new();

    public ProfileConfig GetProfile(string name)
    {
        if (!Profiles.TryGetValue(name, out var cfg))
        {
            cfg = new ProfileConfig();
            Profiles[name] = cfg;
        }
        return cfg;
    }

    public void Normalize()
    {
        Profiles ??= new Dictionary<string, ProfileConfig>();
        foreach (string name in ProfileNames.All)
            GetProfile(name).Normalize();

        // посторонние ключи убираем
        foreach (string key in Profiles.Keys.Where(k => !ProfileNames.All.Contains(k)).ToList())
            Profiles.Remove(key);

        CycleProfiles = (CycleProfiles ?? []).Where(n => ProfileNames.All.Contains(n)).Distinct().ToList();
        if (!AllowTurbo)
        {
            CycleProfiles.Remove("Turbo");
            if (AcProfile == "Turbo") AcProfile = null;
            if (DcProfile == "Turbo") DcProfile = null;
        }
        if (AcProfile is not null && !ProfileNames.All.Contains(AcProfile)) AcProfile = null;
        if (DcProfile is not null && !ProfileNames.All.Contains(DcProfile)) DcProfile = null;

        Widget ??= new WidgetSettings();
        Widget.Normalize();

        if (KeyZoneBounds is null || KeyZoneBounds.Length != 3)
            KeyZoneBounds = [5.75, 11.5, 17.25];
        else
            KeyZoneBounds = KeyZoneBounds.OrderBy(b => b).ToArray();
    }
}
