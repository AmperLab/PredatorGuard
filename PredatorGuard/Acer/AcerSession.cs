using System.Text.Json;
using PredatorGuard.Animations;
using PredatorGuard.Hardware;
using PredatorGuard.Ipc;
using PredatorGuard.Power;
using PredatorGuard.Shared;

namespace PredatorGuard.Acer;

/// <summary>
/// Acer-часть демона: профили по источнику питания, кнопка режима, «врум» при старте,
/// настройки профилей (подсветка/вентиляторы) и канал связи с приложением.
/// </summary>
internal sealed class AcerSession : IDisposable
{
    private readonly Options _options;
    private readonly AcerGaming _gaming;
    private readonly SettingsStore _store;
    private readonly ProfileManager _profiles;
    private readonly TestRunner _tests;
    private IpcServer? _ipc;
    private ModeKeyListener? _keys;
    private long _lastKeyTick;

    // После смены питания прошивка (а иногда и PredatorSense) меняет подсветку уже ПОСЛЕ уведомления Windows,
    // поэтому восстанавливаем её ещё раз с задержкой. То же после переключения режима кнопкой или из приложения.
    private static readonly int[] RestoreDelaysMs = [3000, 7000];
    private readonly Timer _restoreTimer;
    private int _restoreStep;

    public AutoResetEvent KeySignal { get; } = new(false);

    private AcerSession(Options options, AcerGaming gaming, SettingsStore store, IntelMsr msr)
    {
        _options = options;
        _gaming = gaming;
        _store = store;
        _profiles = new ProfileManager(gaming, store, options, msr);
        _tests = new TestRunner(msr, gaming, _profiles, store, options);
        _restoreTimer = new Timer(_ => RestoreLighting());
    }

    public static AcerSession? TryStart(Options options, IntelMsr msr)
    {
        try
        {
            var gaming = AcerGaming.Open();
            var store = new SettingsStore(options);
            var session = new AcerSession(options, gaming, store, msr);
            Log.Ok("Acer WMI подключён.");
            session.StartKeys();
            session.StartIpc();
            return session;
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"Acer WMI недоступен — функции Acer отключены: {ex.Message}");
            return null;
        }
    }

    private void StartKeys()
    {
        try
        {
            _keys = ModeKeyListener.Start(_options.EventClass);
            _keys.KeyEvent += OnKey;
            Log.Ok($"Кнопка режима: подписка на WMI-класс {_keys.EventClass}");
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"Кнопка режима не подключена: {ex.Message}");
        }
    }

    private void StartIpc()
    {
        try
        {
            _ipc = new IpcServer(HandleCommand);
            _profiles.ProfileChanged += e => _ipc?.Broadcast(IpcEvents.ProfileChanged, e);
            _profiles.NeedsKeysChanged += needs =>
                _ipc?.Broadcast(IpcEvents.AnimationState, new AnimationStateDto { NeedsKeys = needs });
            _ipc.Start();
            Log.Ok($"IPC: канал \\\\.\\pipe\\{IpcNames.PipeName} готов.");
        }
        catch (Exception ex)
        {
            Log.Warn($"IPC не запущен: {ex.Message}");
        }
    }

    private void OnKey(byte function, byte key, byte[] raw)
    {
        Log.Info($"WMI-событие Acer: function=0x{function:X2} key=0x{key:X2} raw={BitConverter.ToString(raw)}");

        // По драйверу Linux: function 0x07, key 0x05 — кнопка режима (профили).
        // key 0x04 на моделях с отдельной кнопкой Turbo переключает разгон — его не трогаем.
        if (function != 0x07 || key != 0x05)
            return;

        // Защита от дребезга/дубликатов событий
        long now = Environment.TickCount64;
        if (now - _lastKeyTick < 300)
            return;
        _lastKeyTick = now;

        KeySignal.Set();
    }

    /// <summary>
    /// Выставить профиль для источника питания и заново применить его настройки, даже если профиль не менялся:
    /// прошивка могла уже переключить его сама и при этом сбросить подсветку.
    /// </summary>
    public void ApplyForSource(PowerSource source)
    {
        var settings = _store.Current;
        string? name = source switch
        {
            PowerSource.Ac => settings.AcProfile,
            PowerSource.Battery => settings.DcProfile,
            _ => null,
        };

        try
        {
            if (name is not null && AcerCli.TryParseProfile(name, out var target))
            {
                var current = _gaming.GetProfile();
                if (current != target)
                {
                    var actual = _profiles.Apply(target, source == PowerSource.Battery ? "battery" : "ac");
                    Log.Ok($"Профиль Acer ({source}): {current} → {actual}");
                    ScheduleRestore();
                    return;
                }
            }

            _profiles.Reapply();
        }
        catch (AcerWmiException ex)
        {
            Log.Error($"Профиль Acer ({source}): {ex.Message}");
        }

        ScheduleRestore();
    }

    public ThermalProfile? CurrentMode() => _profiles.Current();

    /// <summary>Уведомление в углу экрана: мощность CPU ограничена прошивкой.</summary>
    public void NotifyClamp(ThermalProfile mode, params string[] lines)
    {
        var message = _profiles.BuildEvent(mode, "limit");
        message.Lines = [.. lines];
        _ipc?.Broadcast(IpcEvents.ProfileChanged, message);
    }

    /// <summary>Настройки процессора для текущего режима (null — режим неизвестен).</summary>
    public PowerProfile? CurrentPlan() => _profiles.CurrentPlan();

    /// <summary>Вернуть лимиты мощности, если их изменила другая программа (режим --no-lock).</summary>
    public void SyncLimits() => _profiles.SyncLimits();

    /// <summary>Проверить, что схема питания соответствует режиму.</summary>
    public void SyncPlan() => _profiles.SyncPlan();

    // Новое событие питания перезапускает отсчёт
    private void ScheduleRestore()
    {
        Interlocked.Exchange(ref _restoreStep, 0);
        _restoreTimer.Change(RestoreDelaysMs[0], Timeout.Infinite);
    }

    private void RestoreLighting()
    {
        try
        {
            _profiles.RestoreLighting(zonesOnly: Volatile.Read(ref _restoreStep) > 0);

            int step = Interlocked.Increment(ref _restoreStep);
            if (step < RestoreDelaysMs.Length)
                _restoreTimer.Change(RestoreDelaysMs[step], Timeout.Infinite);
        }
        catch (Exception ex)   // поток таймера: необработанное исключение уронило бы демон
        {
            Log.Warn($"Восстановление подсветки: {ex.Message}");
        }
    }

    public void CycleProfile()
    {
        var settings = _store.Current;
        if (!settings.ModeKeyEnabled)
            return;

        try
        {
            var order = settings.CycleProfiles
                .Where(n => AcerCli.TryParseProfile(n, out _))
                .Select(n => { AcerCli.TryParseProfile(n, out var p); return p; })
                .ToList();
            if (order.Count == 0)
                return;

            var current = _gaming.GetProfile();
            int index = order.IndexOf(current);
            var next = order[(index + 1) % order.Count];

            var actual = _profiles.Apply(next, "key");
            Log.Ok($"Кнопка режима: {current} → {actual}");
            ScheduleRestore();
        }
        catch (AcerWmiException ex)
        {
            Log.Error($"Кнопка режима: {ex.Message}");
        }
    }

    public void StartupRev(CancellationToken token)
    {
        if (!_store.Current.StartupRev)
            return;

        try
        {
            _gaming.RevEngine(token);
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"«Врум»: {ex.Message}");
        }
    }

    // ── Команды от приложения ────────────────────────────────────────────────

    private readonly object _sensorsLock = new();
    private SensorsDto? _sensorsCache;
    private long _sensorsTick;

    /// <summary>
    /// Датчики читаются через WMI (4 вызова), а WMI общий с анимацией подсветки. Чтобы виджет не отнимал время у анимации,
    /// ответы кэшируются: на 0,7 с обычно и на 2,5 с, пока идёт анимация.
    /// </summary>
    private SensorsDto ReadSensorsCached()
    {
        lock (_sensorsLock)
        {
            long maxAge = _profiles.AnimationRunning ? 2500 : 700;
            if (_sensorsCache is null || Environment.TickCount64 - _sensorsTick > maxAge)
            {
                _sensorsCache = new SensorsDto
                {
                    CpuTemp = _gaming.ReadSensor(AcerGaming.SensorCpuTemp),
                    GpuTemp = _gaming.ReadSensor(AcerGaming.SensorGpuTemp),
                    CpuFanRpm = _gaming.ReadSensor(AcerGaming.SensorCpuFan),
                    GpuFanRpm = _gaming.ReadSensor(AcerGaming.SensorGpuFan),
                };
                _sensorsTick = Environment.TickCount64;
            }
            return _sensorsCache;
        }
    }

    private object? HandleCommand(string cmd, JsonElement? data)
    {
        switch (cmd)
        {
            case IpcCommands.Ping:
                return "pong";

            case IpcCommands.GetState:
                return new StateDto
                {
                    Version = typeof(AcerSession).Assembly.GetName().Version?.ToString(3) ?? "",
                    Profile = _profiles.Current()?.ToString() ?? "",
                    PowerSource = PowerEvents.GetCurrentSource().ToString(),
                    AnimationNeedsKeys = _profiles.NeedsKeys,
                    LimitsAdjustable = _profiles.LimitsAdjustable,
                };

            case IpcCommands.GetSettings:
                return _store.Current;

            case IpcCommands.SaveSettings:
                {
                    var settings = Read<AppSettings>(data);
                    // позицию виджета меняет только агент (команда setWidgetPosition) — окно настроек её не затирает
                    var existing = _store.Current.Widget;
                    settings.Widget ??= new WidgetSettings();
                    settings.Widget.Left = existing.Left;
                    settings.Widget.Top = existing.Top;
                    settings.Profiles ??= new Dictionary<string, ProfileConfig>();
                    foreach (string name in ProfileNames.All)
                        settings.GetProfile(name).CopyCpuFrom(_store.Current.GetProfile(name));
                    _store.Replace(settings);
                    _profiles.Reapply();
                    _ipc?.Broadcast(IpcEvents.SettingsChanged, null);
                    return null;
                }

            case IpcCommands.SetProfile:
                {
                    var dto = Read<SetProfileDto>(data);
                    if (!AcerCli.TryParseProfile(dto.Profile, out var profile))
                        throw new InvalidOperationException($"Неизвестный профиль: {dto.Profile}");
                    _profiles.Apply(profile, "ui");
                    ScheduleRestore();
                    return null;
                }

            case IpcCommands.GetSensors:
                return ReadSensorsCached();

            case IpcCommands.KeyZone:
                _profiles.PostKey(Read<KeyZoneDto>(data).Zone);
                return null;

            case IpcCommands.GetAnimations:
                return AnimationRegistry.Describe();

            case IpcCommands.SetWidgetPosition:
                {
                    var pos = Read<WidgetPositionDto>(data);
                    var current = _store.Current;
                    current.Widget.Left = pos.Left;
                    current.Widget.Top = pos.Top;
                    _store.Replace(current);
                    return null;
                }

            case IpcCommands.StartTest:
                _tests.Start(Read<TestRequestDto>(data).Kind);
                return null;

            case IpcCommands.StopTest:
                _tests.Cancel();
                return null;

            case IpcCommands.GetTest:
                return _tests.GetState(Read<TestRequestDto>(data).Kind);

            case IpcCommands.FactoryCpu:
                ResetCpu(Read<SetProfileDto>(data).Profile);
                return null;

            case IpcCommands.PreviewLighting:
                _profiles.PreviewLighting(Read<LightingConfig>(data));
                return null;

            default:
                throw new InvalidOperationException($"Неизвестная команда: {cmd}");
        }
    }

    /// <summary>Заводские значения: лимиты режима от прошивки и частота без ограничения.</summary>
    private void ResetCpu(string profile)
    {
        if (!ProfileNames.All.Contains(profile))
            throw new InvalidOperationException($"Неизвестный профиль: {profile}");
        if (_tests.IsRunning)
            throw new InvalidOperationException("Идёт тест: сначала остановите его.");

        var settings = _store.Current;
        settings.GetProfile(profile).CopyCpuFrom(new ProfileConfig { CpuMaxMhz = 0 });
        _store.Replace(settings);
        _profiles.ReapplyCpu();
        Log.Ok($"Настройки CPU режима {profile}: заводские.");
    }

    private static T Read<T>(JsonElement? data) where T : class
    {
        if (data is null)
            throw new InvalidOperationException("Нет данных в запросе.");
        return JsonSerializer.Deserialize<T>(data.Value.GetRawText(), IpcJson.Options)
               ?? throw new InvalidOperationException("Не удалось разобрать данные запроса.");
    }

    public void Dispose()
    {
        using (var stopped = new ManualResetEvent(false))
        {
            if (_restoreTimer.Dispose(stopped))
                stopped.WaitOne(3000);   // дождаться идущего восстановления до освобождения WMI
        }
        _ipc?.Dispose();
        _tests.Dispose();
        _keys?.Dispose();
        _profiles.Dispose();
        _gaming.Dispose();
        KeySignal.Dispose();
    }
}
