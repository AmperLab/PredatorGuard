using System.ComponentModel;
using System.Globalization;
using PredatorGuard.Animations;
using PredatorGuard.Hardware;
using PredatorGuard.Power;
using PredatorGuard.Shared;

namespace PredatorGuard.Acer;

/// <summary>
/// Единая точка смены профиля Acer: переключает профиль в прошивке и применяет настройки этого профиля
/// (процессор, подсветка, вентиляторы). Источники смены: кнопка режима, смена питания, приложение (IPC).
/// </summary>
internal sealed class ProfileManager : IDisposable
{
    private readonly AcerGaming _gaming;
    private readonly AcerLighting _lighting;
    private readonly SettingsStore _store;
    private readonly Options _options;
    private readonly FanCurveController _fans;
    private readonly AnimationEngine _engine;
    private readonly PackageLimits _limits;
    private bool _cpuHeld;   // идёт тест: лимиты и частоту временно задаёт он
    private readonly object _sync = new();

    public event Action<ProfileChangedDto>? ProfileChanged;

    /// <summary>Запущенной анимации нужны (или больше не нужны) события нажатий клавиш.</summary>
    public event Action<bool>? NeedsKeysChanged;

    public bool NeedsKeys => _engine.NeedsKeys;

    public bool AnimationRunning => _engine.IsRunning;

    public void PostKey(int zone) => _engine.PostKey(zone);

    public ProfileManager(AcerGaming gaming, SettingsStore store, Options options, IntelMsr msr)
    {
        _gaming = gaming;
        _lighting = new AcerLighting(gaming);
        _store = store;
        _options = options;
        _fans = new FanCurveController(gaming);
        _limits = new PackageLimits(msr);
        _engine = new AnimationEngine(_lighting, () => _store.Current.AnimationDebug);
        _engine.NeedsKeysChanged += needs => NeedsKeysChanged?.Invoke(needs);
    }

    public ThermalProfile? Current()
    {
        try { return _gaming.GetProfile(); }
        catch (AcerWmiException) { return null; }
    }

    /// <summary>Переключить профиль в прошивке, применить его настройки и оповестить подписчиков.</summary>
    /// <returns>Режим, который прошивка включила на самом деле.</returns>
    public ThermalProfile Apply(ThermalProfile profile, string source)
    {
        ThermalProfile actual;
        lock (_sync)
        {
            actual = _gaming.SetProfile(profile, _store.Current.AllowTurbo);
            ApplyProfileConfig(actual);
        }
        ProfileChanged?.Invoke(BuildEvent(actual, source));
        return actual;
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

    /// <summary>
    /// Восстановить подсветку текущего профиля после смены режима: прошивка могла выключить зоны уже после нас.
    /// Идущая анимация не прерывается. Вентиляторы не трогаем.
    /// </summary>
    /// <param name="zonesOnly">Не перезапускать аппаратный эффект: он хранится в прошивке, а перезапуск заметен.</param>
    public void RestoreLighting(bool zonesOnly)
    {
        lock (_sync)
        {
            var current = Current();   // читаем под замком: профиль не сменится между чтением и записью
            if (current is null)
                return;

            var cfg = _store.Current.GetProfile(current.Value.ToString()).Lighting;
            if (_engine.IsRunningWith(cfg))
                _engine.RequestRefresh();
            else if (!zonesOnly || cfg.Mode is "Static" or "Animation")
                ApplyLighting(cfg, force: false);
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
        if (!_cpuHeld)
        {
            ApplyLimits(profile);
            ApplyPlan(profile);
        }
        ApplyLighting(cfg.Lighting, force: false);
        ApplyFans(cfg.Fans);
    }

    // ── Процессор: лимиты мощности (только с --no-lock) ──────────────────────

    /// <summary>Лимиты можно менять на ходу: программа запущена с --no-lock и регистр не заблокирован.</summary>
    public bool LimitsAdjustable => _options.NoLock && !_options.LockOnly && !_limits.IsLocked;

    /// <summary>Что должно быть в MSR 0x610 для режима. Без своих значений — профиль из -p: заводской лимит режима ниже и действует он.</summary>
    public ulong ExpectedLimits(ThermalProfile mode)
    {
        var cfg = _store.Current.GetProfile(mode.ToString());
        return cfg.CpuPl1Watts is { } pl1
            ? PackageLimits.Encode(pl1, cfg.CpuPl2Watts ?? pl1)
            : _options.Profile.BuildLockedPowerLimit() & ~PowerLimit.LockBit;
    }

    private void ApplyLimits(ThermalProfile mode)
    {
        if (!_options.NoLock || _options.LockOnly)
            return;

        ulong expected = ExpectedLimits(mode);
        if (_limits.Matches(expected))
            return;

        switch (_limits.Write(expected))
        {
            case LimitResult.Ok:
                Log.Ok($"Лимиты CPU ({mode}): PL1 {(expected & 0x7FFF) / 8} Вт, PL2 {((expected >> 32) & 0x7FFF) / 8} Вт.");
                break;
            case LimitResult.Locked:
                Log.Warn("Лимиты CPU заблокированы прежним запуском — изменятся после перезагрузки.");
                break;
            default:
                Log.Error("Лимиты CPU не записались.");
                break;
        }
    }

    /// <summary>Вернуть лимиты, если их изменила другая программа.</summary>
    public void SyncLimits()
    {
        lock (_sync)
        {
            if (!_cpuHeld && Current() is { } mode)
                ApplyLimits(mode);
        }
    }

    /// <summary>Заново применить лимиты и частоту текущего режима (после тестов и смены настроек CPU).</summary>
    public void ReapplyCpu()
    {
        lock (_sync)
        {
            if (Current() is not { } mode)
                return;
            ApplyLimits(mode);
            ApplyPlan(mode);
        }
    }

    /// <summary>На время теста не возвращать лимиты и частоту из настроек: иначе редкая проверка сбила бы замер.</summary>
    public void HoldCpu()
    {
        lock (_sync)
        {
            if (_options.LockOnly || _options.NoPlan || _options.NoEnforcePlan && IsForeignScheme())
                throw new InvalidOperationException("Тесту нужно менять частоту, а программе запрещено трогать схему питания (--lock-only, --no-plan или --no-enforce-plan).");
            _cpuHeld = true;
        }
    }

    public void ReleaseCpu()
    {
        lock (_sync)
        {
            if (!_cpuHeld)
                return;
            _cpuHeld = false;
            ReapplyCpu();
        }
    }

    /// <summary>Временный потолок частоты на время теста, МГц (0 — без ограничения). Вернёт <see cref="ReleaseCpu"/>.</summary>
    public void ApplyTestFrequency(ThermalProfile mode, int mhz)
    {
        lock (_sync)
        {
            var plan = PlanFor(mode) with { MaxRatio = (byte)(mhz / 100), TurboMaxRatio = 0 };
            PowerPlan.Apply(plan, _options.BatteryPlanProfile ?? plan);
        }
    }

    // ── Процессор: EPP и потолок частоты ─────────────────────────────────────

    /// <summary>Настройки процессора Windows (от сети) для режима Acer.</summary>
    private PowerProfile PlanFor(ThermalProfile mode) =>
        ModePlan.For(mode, _options.Profile, _store.Current.GetProfile(mode.ToString()));

    /// <summary>То же для текущего режима; null — режим прочитать не удалось.</summary>
    public PowerProfile? CurrentPlan() => Current() is { } mode ? PlanFor(mode) : null;

    private void ApplyPlan(ThermalProfile mode)
    {
        if (_options.LockOnly || _options.NoPlan)
            return;

        try
        {
            if (_options.NoEnforcePlan && IsForeignScheme())
                return;   // пользователь сам выбрал другую схему и просил её не трогать

            var plan = PlanFor(mode);
            PowerPlan.Apply(plan, _options.BatteryPlanProfile ?? plan);
            Log.Ok($"Процессор ({mode}): от сети EPP {plan.EppPercent} %, {FrequencyText(plan)}");
        }
        catch (Win32Exception ex)
        {
            Log.Error($"Схема электропитания ({mode}): {ex.Message}");
        }
    }

    /// <summary>
    /// Редкая проверка: вернуть схему, если её сменили или её значения не соответствуют режиму
    /// (режим переключили из консоли, схему перезаписала другая программа).
    /// EPP проверяем, только если он задан в settings.json: иначе его может подстраивать Intel DTT,
    /// и мы каждые 5 минут переписывали бы его значение, а он — наше.
    /// </summary>
    public void SyncPlan()
    {
        lock (_sync)
        {
            if (_cpuHeld || Current() is not { } mode)
                return;

            var plan = PlanFor(mode);
            Guid active = PowerPlan.GetActiveScheme();
            bool eppIsUserSet = _store.Current.GetProfile(mode.ToString()).CpuEppPercent is not null;
            uint? epp = PowerPlan.Read(active, PowerPlan.PerfEpp1).Ac;
            bool actual = !IsForeignScheme()
                          && (!eppIsUserSet || epp == plan.EppPercent)
                          && PowerPlan.Read(active, PowerPlan.ProcFreqMax1).Ac == plan.MaxFrequencyMHz;
            if (actual)
                return;

            Log.Warn($"Схема «{PowerPlan.GetSchemeName(active)}» не соответствует режиму {mode} " +
                     $"(EPP {epp} %, макс. {PowerPlan.Read(active, PowerPlan.ProcFreqMax1).Ac} МГц) — применяю заново.");
            ApplyPlan(mode);
        }
    }

    // своей схемы может не быть (политика запретила создать) — тогда значения пишутся в активную, и она не «чужая»
    private static bool IsForeignScheme() =>
        PowerPlan.GetActiveScheme() != PowerPlan.OwnScheme && PowerPlan.SchemeExists(PowerPlan.OwnScheme);

    private static string FrequencyText(PowerProfile plan) =>
        plan.MaxFrequencyMHz == 0 ? "частота без ограничения" : $"до {plan.MaxFrequencyMHz} МГц";

    // ── Подсветка ────────────────────────────────────────────────────────────

    private void ApplyLighting(LightingConfig cfg, bool force)
    {
        if (!cfg.Enabled && !force)
        {
            _engine.Stop();
            return;
        }

        Log.Info($"Подсветка: {cfg.Mode} {cfg.Animation}, яркость {cfg.Brightness} %.");

        if (cfg.Mode == "Animation")
        {
            var animation = AnimationRegistry.Create(cfg.Animation);
            if (animation is not null)
            {
                _engine.Start(animation, cfg);   // сам останавливает прежнюю и готовит клавиатуру
                return;
            }
            _engine.Stop();
            Log.Warn($"Анимация «{cfg.Animation}» не найдена (проверьте имя в настройках профиля).");
            return;
        }

        _engine.Stop();
        byte brightness = (byte)Math.Clamp(cfg.Brightness, 0, 100);
        try
        {
            if (cfg.Mode == "Static")
            {
                _lighting.EnterZoneMode(brightness);
                for (int zone = 0; zone < 4; zone++)
                {
                    var (r, g, b) = ParseColor(cfg.Zones[zone]);
                    _lighting.WriteZone(zone, r, g, b);
                    Thread.Sleep(15);
                }
            }
            else
            {
                _lighting.Wake(brightness);
                var (r, g, b) = ParseColor(cfg.EffectColor);
                _lighting.SetEffect(EffectNumber(cfg.Mode), (byte)cfg.Speed, brightness, (byte)cfg.Direction, r, g, b);
            }
            Log.Info($"Состояние подсветки в прошивке: {StateText()}");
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

        if (!_options.LockOnly && !_options.NoPlan)
        {
            var modePlan = PlanFor(profile);
            var plan = power == PowerSource.Battery ? (_options.BatteryPlanProfile ?? modePlan) : modePlan;
            lines.Add($"Windows: EPP {plan.EppPercent} %, {FrequencyText(plan)}");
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
