using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PredatorGuard.Shared;
using PredatorGuard.UI.Services;

namespace PredatorGuard.UI;

/// <summary>
/// Приложение работает в двух режимах — это РАЗНЫЕ процессы, чтобы сбой окна настроек не убивал остальное:
///  • агент (--agent): трей, кнопка Predator, уведомления о смене режима, виджет. Автозапуск при входе, без окна.
///  • окно настроек (--settings): запускается агентом по кнопке Predator или из трея и закрывается как обычная программа.
/// Запуск без аргументов (ярлык): если агент уже работает — просит его открыть настройки, иначе становится агентом.
/// </summary>
public partial class App : Application
{
    private const string AgentMutexName = @"Local\PredatorGuard.Agent";
    private const string AgentOpenEventName = @"Local\PredatorGuard.Agent.OpenSettings";
    private const string SettingsMutexName = @"Local\PredatorGuard.Settings";
    private const string SettingsShowEventName = @"Local\PredatorGuard.Settings.Show";

    private Mutex? _mutex;
    private EventWaitHandle? _event;
    private MainWindow? _main;
    private ToastWindow? _toast;
    private WidgetWindow? _widget;
    private TrayService? _tray;
    private RawKeyHook? _keys;

    public DaemonClient Client { get; } = new();
    public AppSettings Settings { get; private set; } = new();
    public string ActiveProfile { get; private set; } = "";
    public bool IsAgent { get; private set; }
    public List<AnimationInfoDto> Animations { get; private set; } = new();

    /// <summary>Запущена анимация, которой нужны нажатия клавиш: только тогда агент присылает демону зоны нажатий.</summary>
    private volatile bool _needsKeys;

    public App()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            UiLog.Error("UI", args.Exception);
            args.Handled = true;   // не даём приложению упасть из-за одной ошибки интерфейса
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            UiLog.Error("Domain", args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            UiLog.Error("Task", args.Exception);
            args.SetObserved();
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool settingsArg = Array.Exists(e.Args, a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
        bool agentArg = Array.Exists(e.Args, a => a.Equals("--agent", StringComparison.OrdinalIgnoreCase));

        if (settingsArg)
        {
            StartSettingsMode();
            return;
        }

        _mutex = new Mutex(true, AgentMutexName, out bool firstAgent);
        if (!firstAgent)
        {
            // агент уже работает; обычный запуск ярлыком просто просит его открыть настройки
            if (!agentArg)
                SignalEvent(AgentOpenEventName);
            Shutdown();
            return;
        }

        StartAgentMode(openSettings: !agentArg);
    }

    private static void SignalEvent(string name)
    {
        try
        {
            using var handle = new EventWaitHandle(false, EventResetMode.AutoReset, name);
            handle.Set();
        }
        catch (Exception ex)
        {
            UiLog.Error("SignalEvent", ex);
        }
    }

    // ═════════════ Режим агента ═════════════

    private void StartAgentMode(bool openSettings)
    {
        IsAgent = true;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        UiLog.Info("Агент запущен.");

        _event = new EventWaitHandle(false, EventResetMode.AutoReset, AgentOpenEventName);
        ThreadPool.RegisterWaitForSingleObject(_event,
            (_, _) => Dispatcher.BeginInvoke(new Action(OpenSettings)), null, Timeout.Infinite, false);

        Settings.Normalize();

        _tray = new TrayService();
        _tray.OpenRequested += OpenSettings;
        _tray.ExitRequested += ExitAgent;
        _tray.WidgetToggled += OnWidgetToggled;
        _tray.ProfileRequested += OnTrayProfile;

        try
        {
            _keys = new RawKeyHook();
            _keys.PredatorKeyPressed += () => Dispatcher.BeginInvoke(new Action(async () =>
            {
                // ждём, не нажмут ли следом L (анти-кот)
                await Task.Delay(CatLock.ChordWindowMs);
                if (Environment.TickCount64 - CatLock.LastChordTick > CatLock.ChordWindowMs + 300)
                    OpenSettings();
            }));
            _keys.KeyPressed += OnAnyKey;
        }
        catch (Exception ex)
        {
            UiLog.Error("RawKeyHook", ex);
        }

        Client.EventReceived += OnAgentDaemonEvent;
        Client.ConnectionChanged += connected =>
            Dispatcher.BeginInvoke(new Action(async () => await OnAgentConnectionAsync(connected)));
        Client.Start();

        Task.Run(Autostart.Ensure);
        CatLock.Start();

        if (openSettings)
            OpenSettings();
    }

    /// <summary>Открыть окно настроек: отдельным процессом, либо вынести на передний план уже открытое.</summary>
    private void OpenSettings()
    {
        try
        {
            if (Mutex.TryOpenExisting(SettingsMutexName, out var existing))
            {
                existing.Dispose();
                SignalEvent(SettingsShowEventName);
                return;
            }

            string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (exe.Length == 0)
                return;

            Process.Start(new ProcessStartInfo(exe, "--settings") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            UiLog.Error("OpenSettings", ex);
        }
    }

    /// <summary>
    /// Нажата клавиша: если сейчас идёт анимация, которой это нужно, определяем зону и шлём демону ТОЛЬКО номер зоны.
    /// Коды клавиш никуда не передаются и не сохраняются.
    /// </summary>
    private void OnAnyKey(ushort makeCode, bool e0)
    {
        if (!_needsKeys)
            return;

        int? zone = KeyLayout.ZoneOf(makeCode, e0, Settings.KeyZoneBounds);
        if (zone is null)
            return;

        _ = Client.NotifyAsync(IpcCommands.KeyZone, new KeyZoneDto { Zone = zone.Value });
    }

    private void ExitAgent()
    {
        _tray?.Dispose();
        _keys?.Dispose();
        Client.Dispose();
        _widget?.Close();
        _toast?.Close();
        Shutdown();
    }

    private async Task OnAgentConnectionAsync(bool connected)
    {
        _tray?.SetTooltip(connected ? "PredatorGuard" : "PredatorGuard — демон не запущен");
        if (connected)
            await RefreshFromDaemonAsync();
    }

    private void OnAgentDaemonEvent(string name, JsonElement? data)
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (name == IpcEvents.ProfileChanged && data is not null)
                {
                    var dto = JsonSerializer.Deserialize<ProfileChangedDto>(data.Value.GetRawText(), IpcJson.Options);
                    if (dto is null)
                        return;

                    ActiveProfile = dto.Profile;
                    _widget?.SetMode(dto.Profile);
                    _tray?.SetTooltip($"PredatorGuard — {ProfileNames.Title(dto.Profile)}");

                    if (Settings.ShowToast)
                    {
                        _toast ??= new ToastWindow();
                        _toast.ShowToast(dto);
                    }
                }
                else if (name == IpcEvents.AnimationState && data is not null)
                {
                    var state = JsonSerializer.Deserialize<AnimationStateDto>(data.Value.GetRawText(), IpcJson.Options);
                    _needsKeys = state?.NeedsKeys == true;
                }
                else if (name == IpcEvents.SettingsChanged)
                {
                    await RefreshFromDaemonAsync();
                }
            }
            catch (Exception ex)
            {
                UiLog.Error("OnAgentDaemonEvent", ex);
            }
        }));
    }

    public void ApplySettings()
    {
        if (!IsAgent)
            return;

        if (Settings.Widget.Enabled)
        {
            if (_widget is null)
            {
                _widget = new WidgetWindow(Client);
                _widget.PositionChanged += OnWidgetMoved;
            }
            _widget.Configure(Settings.Widget);
            _widget.SetMode(ActiveProfile);
            if (!_widget.IsVisible)
                _widget.Show();
        }
        else if (_widget is { IsVisible: true })
        {
            _widget.StopAndHide();
        }

        _tray?.SetWidgetChecked(Settings.Widget.Enabled);
        _tray?.SetTurboVisible(Settings.AllowTurbo);
    }

    private async void OnWidgetToggled(bool enabled)
    {
        try
        {
            // берём свежие настройки демона и меняем только флаг виджета
            var fresh = await Client.GetAsync<AppSettings>(IpcCommands.GetSettings);
            fresh.Normalize();
            fresh.Widget.Enabled = enabled;
            Settings = fresh;
            ApplySettings();
            await Client.RequestAsync(IpcCommands.SaveSettings, fresh);
        }
        catch (Exception ex)
        {
            UiLog.Error("OnWidgetToggled", ex);
        }
    }

    private async void OnWidgetMoved(double left, double top)
    {
        try
        {
            await Client.RequestAsync(IpcCommands.SetWidgetPosition, new WidgetPositionDto { Left = left, Top = top });
        }
        catch (Exception ex)
        {
            UiLog.Error("OnWidgetMoved", ex);
        }
    }

    private async void OnTrayProfile(string profile)
    {
        try
        {
            await Client.RequestAsync(IpcCommands.SetProfile, new SetProfileDto { Profile = profile });
        }
        catch (Exception ex)
        {
            UiLog.Error("OnTrayProfile", ex);
            _tray?.SetTooltip("Ошибка: " + ex.Message);
        }
    }

    // ═════════════ Режим окна настроек ═════════════

    private void StartSettingsMode()
    {
        _mutex = new Mutex(true, SettingsMutexName, out bool first);
        if (!first)
        {
            SignalEvent(SettingsShowEventName);
            Shutdown();
            return;
        }

        IsAgent = false;
        _event = new EventWaitHandle(false, EventResetMode.AutoReset, SettingsShowEventName);
        ThreadPool.RegisterWaitForSingleObject(_event,
            (_, _) => Dispatcher.BeginInvoke(new Action(FocusMain)), null, Timeout.Infinite, false);

        Settings.Normalize();
        Client.EventReceived += OnSettingsDaemonEvent;
        Client.ConnectionChanged += connected =>
            Dispatcher.BeginInvoke(new Action(async () => await OnSettingsConnectionAsync(connected)));
        Client.Start();

        // Если окно не создалось, процесс обязан завершиться: иначе он держит мьютекс без окна,
        // и все следующие нажатия кнопки Predator уходят в него.
        try
        {
            _main = new MainWindow();
            MainWindow = _main;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            _main.Show();
            FocusMain();
        }
        catch (Exception ex)
        {
            UiLog.Error("StartSettingsMode", ex);
            MessageBox.Show(ex.GetBaseException().Message, "PredatorGuard: окно не открылось");
            Shutdown();
        }
    }

    private void FocusMain()
    {
        if (_main is null)
            return;

        if (!_main.IsVisible)
            _main.Show();
        if (_main.WindowState == WindowState.Minimized)
            _main.WindowState = WindowState.Normal;

        _main.Activate();
        _main.Topmost = true;
        _main.Topmost = false;
    }

    private async Task OnSettingsConnectionAsync(bool connected)
    {
        _main?.SetConnection(connected);
        if (connected)
            await RefreshFromDaemonAsync();
    }

    private void OnSettingsDaemonEvent(string name, JsonElement? data)
    {
        // окно настроек реагирует только на смену профиля; чужие правки настроек не затирают то, что вы сейчас редактируете
        if (name != IpcEvents.ProfileChanged || data is null)
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            var dto = JsonSerializer.Deserialize<ProfileChangedDto>(data.Value.GetRawText(), IpcJson.Options);
            if (dto is null)
                return;
            ActiveProfile = dto.Profile;
            _main?.SetActiveProfile(dto.Profile);
        }));
    }

    // ═════════════ Общее ═════════════

    private async Task RefreshFromDaemonAsync()
    {
        try
        {
            var settings = await Client.GetAsync<AppSettings>(IpcCommands.GetSettings);
            var state = await Client.GetAsync<StateDto>(IpcCommands.GetState);

            settings.Normalize();
            Settings = settings;
            ActiveProfile = state.Profile;
            _needsKeys = state.AnimationNeedsKeys;

            if (!IsAgent)
            {
                try { Animations = await Client.GetAsync<List<AnimationInfoDto>>(IpcCommands.GetAnimations); }
                catch (Exception ex) { UiLog.Error("GetAnimations", ex); }
            }

            if (IsAgent)
            {
                ApplySettings();
                _widget?.SetMode(ActiveProfile);
            }
            else
            {
                _main?.SetSettings(Settings);
                _main?.SetActiveProfile(ActiveProfile);
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("RefreshFromDaemon", ex);
        }
    }

    public async Task SaveSettingsAsync()
    {
        Settings.Normalize();
        await Client.RequestAsync(IpcCommands.SaveSettings, Settings);
    }
}
