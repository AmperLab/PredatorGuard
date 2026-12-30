using System.Globalization;
using PredatorGuard.Animations;
using PredatorGuard.Power;
using PredatorGuard.Shared;

namespace PredatorGuard.Acer;

/// <summary>
/// Единая точка смены профиля Acer: переключает профиль в прошивке и применяет настройки этого профиля
/// (подсветка, вентиляторы). Источники смены: кнопка режима, смена питания, приложение (IPC).
/// </summary>
internal sealed class ProfileManager : IDisposable
{
    private readonly AcerGaming _gaming;
    private readonly AcerLighting _lighting;
    private readonly SettingsStore _store;
    private readonly Options _options;
    private readonly FanCurveController _fans;
    private readonly AnimationEngine _engine;
    private readonly object _sync = new();

    public event Action<ProfileChangedDto>? ProfileChanged;

    /// <summary>Запущенной анимации нужны (или больше не нужны) события нажатий клавиш.</summary>
    public event Action<bool>? NeedsKeysChanged;

    public bool NeedsKeys => _engine.NeedsKeys;

    public bool AnimationRunning => _engine.IsRunning;

    public void PostKey(int zone) => _engine.PostKey(zone);

    public ProfileManager(AcerGaming gaming, SettingsStore store, Options options)
    {
        _gaming = gaming;
        _lighting = new AcerLighting(gaming);
        _store = store;
        _options = options;
        _fans = new FanCurveController(gaming);
        _engine = new AnimationEngine(_lighting, () => _store.Current.AnimationDebug);
        _engine.NeedsKeysChanged += needs => NeedsKeysChanged?.Invoke(needs);
    }

    public ThermalProfile? Current()
    {
        try { return _gaming.GetProfile(); }
        catch (AcerWmiException) { return null; }
    }

    /// <summary>Переключить профиль в прошивке, применить его настройки и оповестить подписчиков.</summary>
    public void Apply(ThermalProfile profile, string source)
    {
        lock (_sync)
        {
            _gaming.SetProfile(profile, _store.Current.AllowTurbo);
            ApplyProfileConfig(profile);
        }
        ProfileChanged?.Invoke(BuildEvent(profile, source));
    }

    /// <summary>Применить настройки текущего профиля заново (после сохранения настроек / при старте демона).</summary>
    public void Reapply()
    {
        var current = Current();
        if (current is null)
            return;

        lock (_sync)
            ApplyProfileConfig(current.Value);
    }

    /// <summary>Заново применить только подсветку текущего профиля (вентиляторы не трогаем).</summary>
    public void ReapplyLighting()
    {
        lock (_sync)
        {
            var current = Current();   // читаем под замком: профиль не сменится между чтением и записью
            if (current is not null)
                ApplyLighting(_store.Current.GetProfile(current.Value.ToString()).Lighting, force: false);
        }
    }

    public void PreviewLighting(LightingConfig config)
    {
        lock (_sync)
        {
            config.Normalize();
            ApplyLighting(config, force: true);
        }
    }

    private void ApplyProfileConfig(ThermalProfile profile)
    {
        var cfg = _store.Current.GetProfile(profile.ToString());
        ApplyLighting(cfg.Lighting, force: false);
        ApplyFans(cfg.Fans);
    }

    // ── Подсветка ────────────────────────────────────────────────────────────

    private void ApplyLighting(LightingConfig cfg, bool force)
    {
        if (!cfg.Enabled && !force)
        {
            _engine.Stop();
            return;
        }

        try
        {
            _engine.Stop();
            _lighting.Wake((byte)(cfg.Mode == "Animation" ? 100 : Math.Clamp(cfg.Brightness, 0, 100)));
            Log.Info($"Подсветка: {cfg.Mode} {cfg.Animation}, яркость {cfg.Brightness} %, " +
                     $"состояние прошивки после пробуждения: {StateText()}");

            if (cfg.Mode == "Animation")
            {
                var animation = AnimationRegistry.Create(cfg.Animation);
                if (animation is null)
                {
                    Log.Warn($"Анимация «{cfg.Animation}» не найдена (проверьте имя в настройках профиля).");
                    return;
                }
                _engine.Start(animation, cfg);
                return;
            }

            byte brightness = (byte)Math.Clamp(cfg.Brightness, 0, 100);

            if (cfg.Mode == "Static")
            {
                _lighting.SetBrightness(brightness);   // переводит подсветку в статический режим и задаёт яркость
                Thread.Sleep(60);
                for (int zone = 0; zone < 4; zone++)
                {
                    var (r, g, b) = ParseColor(cfg.Zones[zone]);
                    _lighting.SetStatic((byte)(1 << zone), r, g, b);
                }
            }
            else
            {
                var (r, g, b) = ParseColor(cfg.EffectColor);
                _lighting.SetEffect(EffectNumber(cfg.Mode), (byte)cfg.Speed, brightness, (byte)cfg.Direction, r, g, b);
            }
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"Подсветка: {ex.Message}");
        }
    }

    // только для журнала: сбой чтения не должен отменять применение подсветки
    private string StateText()
    {
        try { return BitConverter.ToString(_lighting.ReadState()); }
        catch (AcerWmiException ex) { return ex.Message; }
    }

    private static byte EffectNumber(string mode) => mode switch
    {
        "Breath" => 1,
        "Neon" => 2,
        "Wave" => 3,
        "Shifting" => 4,
        "Zoom" => 5,
        _ => 3,
    };

    private static (byte R, byte G, byte B) ParseColor(string hex)
    {
        try
        {
            return (byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
        catch
        {
            return (255, 255, 255);
        }
    }

    // ── Вентиляторы ──────────────────────────────────────────────────────────

    private void ApplyFans(FanConfig cfg)
    {
        try
        {
            switch (cfg.Mode)
            {
                case "Curve":
                    _fans.Start(cfg);
                    break;

                case "Turbo":
                    _fans.Stop(restoreAuto: false);
                    _gaming.SetFanMode(FanMode.Turbo);
                    break;

                case "Fixed":
                    _fans.Stop(restoreAuto: false);
                    _gaming.SetFanSpeedPercent(FanId.Cpu, cfg.FixedCpu);
                    _gaming.SetFanSpeedPercent(FanId.Gpu, cfg.FixedGpu);
                    _gaming.SetFanMode(FanMode.Custom);
                    break;

                default:
                    _fans.Stop(restoreAuto: false);
                    _gaming.SetFanMode(FanMode.Auto);
                    break;
            }
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"Вентиляторы: {ex.Message}");
        }
    }

    // ── Сводка для уведомления ───────────────────────────────────────────────

    public ProfileChangedDto BuildEvent(ThermalProfile profile, string source)
    {
        var settings = _store.Current;
        var cfg = settings.GetProfile(profile.ToString());
        var power = PowerEvents.GetCurrentSource();

        var lines = new List<string>
        {
            $"Вентиляторы: {FanText(cfg.Fans)}",
            $"Подсветка: {LightText(cfg.Lighting)}",
            power == PowerSource.Battery ? "Питание: от батареи" : "Питание: от сети",
        };

        if (!_options.LockOnly)
        {
            var plan = power == PowerSource.Battery ? (_options.BatteryPlanProfile ?? _options.Profile) : _options.Profile;
            lines.Add($"Windows: EPP {plan.EppPercent} %, до {plan.MaxFrequencyMHz} МГц");
        }

        return new ProfileChangedDto
        {
            Profile = profile.ToString(),
            Source = source,
            PowerSource = power.ToString(),
            Lines = lines,
        };
    }

    private static string FanText(FanConfig fans) => fans.Mode switch
    {
        "Curve" => "кривая",
        "Turbo" => "максимум",
        "Fixed" => $"фикс. {fans.FixedCpu}/{fans.FixedGpu} %",
        _ => "авто",
    };

    private static string LightText(LightingConfig light)
    {
        if (!light.Enabled)
            return "не меняется";

        string mode = light.Mode switch
        {
            "Static" => "статика",
            "Breath" => "дыхание",
            "Neon" => "неон",
            "Wave" => "волна",
            "Shifting" => "смена цвета",
            "Zoom" => "зум",
            "Animation" => $"анимация {light.Animation}",
            _ => light.Mode,
        };
        return $"{mode}, яркость {light.Brightness} %";
    }

    public void Dispose()
    {
        _engine.Dispose();
        _fans.Dispose();
    }
}
