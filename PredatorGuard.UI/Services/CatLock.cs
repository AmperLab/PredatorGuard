using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PredatorGuard.UI.Services;

internal sealed class CatLockConfig
{
    public bool Enabled { get; set; }
    public int Minutes { get; set; } = 5;
    public bool Alarm { get; set; } = true;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PredatorGuard", "anticat.json");

    private static CatLockConfig _cached = new();
    private static DateTime _cachedStamp;

    /// <summary>Вызывается раз в секунду, поэтому файл читается только после изменения.</summary>
    public static CatLockConfig Load()
    {
        try
        {
            var file = new FileInfo(FilePath);
            if (!file.Exists)
                return new();
            if (file.LastWriteTimeUtc != _cachedStamp)
            {
                _cached = JsonSerializer.Deserialize<CatLockConfig>(File.ReadAllText(FilePath)) ?? new();
                _cachedStamp = file.LastWriteTimeUtc;
            }
            return _cached;
        }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) { UiLog.Error("CatLockConfig.Save", ex); }
    }
}

/// <summary>«Анти-кот»: живёт в агенте на своём потоке, чтобы хуки ввода не тормозил остальной UI.</summary>
internal sealed class CatLock
{
    public const string LockEventName = @"Local\PredatorGuard.Lock";
    public const string TestEventName = @"Local\PredatorGuard.TestSiren";

    // LCtrl + RShift + Q + P
    private static readonly HashSet<int> Combo = new() { 0xA2, 0xA1, 0x51, 0x50 };

    private readonly HashSet<int> _down = new();
    private Dispatcher _ui = null!;
    private Dispatcher _input = null!;   // отдельный поток только для хуков: его ничто не должно задерживать
    private HookProc _kbProc = null!, _msProc = null!;
    private IntPtr _kb, _ms;
    private CatLockConfig _cfg = new();
    private volatile bool _locked;
    private long _predatorTick, _lockedAt;

    /// <summary>Когда последний раз нажали Predator + L (чтобы кнопка в этом случае не открывала настройки).</summary>
    public static long LastChordTick => Interlocked.Read(ref _chordTick);
    private static long _chordTick = -10_000;
    public const int ChordWindowMs = 700;
    private long _lastInput, _lastTick, _lastKey, _alarmUntil;
    private Window? _badge, _overlay;
    private DispatcherTimer _grace = null!, _flash = null!;
    private WasapiOut? _player;
    private WaveStream? _sound;
    private EventWaitHandle? _testEvent;
    private AudioEndpointVolume? _vol;
    private float _oldVol;
    private bool _oldMute;
    private int _frame;
    private EventWaitHandle? _lockEvent;

    public static void Start()
    {
        var thread = new Thread(() =>
        {
            try { new CatLock().Run(); Dispatcher.Run(); }
            catch (Exception ex) { UiLog.Error("CatLock", ex); }
        }) { IsBackground = true, Name = "CatLock" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Run()
    {
        _ui = Dispatcher.CurrentDispatcher;
        // ошибка в этом потоке не должна ронять агент и оставлять ввод заблокированным
        _ui.UnhandledException += (_, e) => { UiLog.Error("CatLock", e.Exception); e.Handled = true; Unlock(); };
        _kbProc = Keyboard;
        _msProc = Mouse;
        _lastInput = _lastTick = Environment.TickCount64;

        _grace = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _grace.Tick += (_, _) => { _grace.Stop(); Alarm(); };
        _flash = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _flash.Tick += (_, _) => Flash();

        using (var ready = new ManualResetEventSlim())
        {
            var thread = new Thread(() =>
            {
                _input = Dispatcher.CurrentDispatcher;
                _input.UnhandledException += (_, e) => { UiLog.Error("CatLock.Input", e.Exception); e.Handled = true; };
                ready.Set();
                Dispatcher.Run();
            }) { IsBackground = true, Name = "CatLockInput", Priority = ThreadPriority.Highest };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
        }

        var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        poll.Tick += (_, _) => Poll();
        poll.Start();

        _lockEvent = new EventWaitHandle(false, EventResetMode.AutoReset, LockEventName);
        ThreadPool.RegisterWaitForSingleObject(_lockEvent, (_, _) => _ui.InvokeAsync(async () =>
        {
            await Task.Delay(3000);   // время убрать руки
            Lock();
        }), null, Timeout.Infinite, false);

        _testEvent = new EventWaitHandle(false, EventResetMode.AutoReset, TestEventName);
        ThreadPool.RegisterWaitForSingleObject(_testEvent,
            (_, _) => _ui.InvokeAsync(() => Alarm(test: true)), null, Timeout.Infinite, false);
    }

    private void Poll()
    {
        long now = Environment.TickCount64;
        if (now - _lastTick > 10_000) _lastInput = now;   // был сон: отсчёт заново
        _lastTick = now;
        if (_locked) return;

        _cfg = CatLockConfig.Load();
        if (_kb == IntPtr.Zero) { Hook(); _lastInput = now; }
        else if (_cfg.Enabled && now - _lastInput >= Math.Max(1, _cfg.Minutes) * 60_000L) Lock();
    }

    // ставить и снимать хуки надо на том потоке, где крутится их цикл сообщений
    private void Hook() => _input.Invoke(() =>
    {
        RemoveHooks();
        _down.Clear();
        IntPtr module = GetModuleHandle(null);
        _kb = SetWindowsHookEx(13, _kbProc, module, 0);
        _ms = SetWindowsHookEx(14, _msProc, module, 0);
    });

    private void RemoveHooks()
    {
        if (_kb != IntPtr.Zero) UnhookWindowsHookEx(_kb);
        if (_ms != IntPtr.Zero) UnhookWindowsHookEx(_ms);
        _kb = _ms = IntPtr.Zero;
    }

    private void Lock()
    {
        if (_locked) return;
        _cfg = CatLockConfig.Load();
        Hook();                       // переустанавливаем: Windows могла молча снять старый хук
        if (_kb == IntPtr.Zero) return;
        _locked = true;
        _lockedAt = Environment.TickCount64;

        var text = new TextBlock
        {
            Text = "🔒 Анти-кот: ввод заблокирован\nLCtrl + RShift + Q + P",
            Foreground = new SolidColorBrush(Color.FromRgb(0xFA, 0xF9, 0xF5)),
            FontSize = 16, TextAlignment = TextAlignment.Center
        };
        _badge = Overlay(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x57)),
            BorderThickness = new Thickness(2), Padding = new Thickness(18, 10, 18, 10), Child = text
        });
        _badge.SizeToContent = SizeToContent.WidthAndHeight;
        _badge.Top = 12;
        _badge.Loaded += (_, _) => _badge.Left = (SystemParameters.PrimaryScreenWidth - _badge.ActualWidth) / 2;
        _badge.Show();
    }

    private void Unlock()
    {
        _locked = false;
        _grace.Stop();
        StopAlarm();
        _badge?.Close();
        _badge = null;
        _lastInput = Environment.TickCount64;
    }

    private IntPtr Keyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        // программный ввод (ИИ-агент, SendInput) пропускаем и не считаем за активность
        if (code < 0 || (Marshal.ReadInt32(lParam, 8) & 0x10) != 0)
            return CallNextHookEx(_kb, code, wParam, lParam);

        long now = _lastInput = Environment.TickCount64;
        int vk = Marshal.ReadInt32(lParam), msg = (int)wParam;
        if (!_locked)
        {
            bool down = msg is 0x100 or 0x104;
            bool predator = Marshal.ReadInt32(lParam, 4) == 0x75 && (Marshal.ReadInt32(lParam, 8) & 0x01) != 0;
            if (down && predator) _predatorTick = now;
            else if (down && vk == 0x4C && now - _predatorTick < ChordWindowMs)   // Predator + L
            {
                _predatorTick = 0;
                Interlocked.Exchange(ref _chordTick, now);
                _ui.InvokeAsync(Lock);
                return 1;   // букву не печатаем
            }
            return CallNextHookEx(_kb, code, wParam, lParam);
        }

        if (now - _lastKey > 5000) _down.Clear();   // «залипшие» после Ctrl+Alt+Del
        _lastKey = now;
        if (msg is 0x101 or 0x105) { _down.Remove(vk); return 1; }

        _down.Add(vk);
        if (Combo.IsSubsetOf(_down)) _ui.InvokeAsync(Unlock);
        else if (_down.IsSubsetOf(Combo)) _ui.InvokeAsync(() => { if (_locked) _grace.Start(); });   // даём добрать комбо
        else _ui.InvokeAsync(Alarm);
        return 1;
    }

    private IntPtr Mouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0 || (Marshal.ReadInt32(lParam, 12) & 0x1) != 0)
            return CallNextHookEx(_ms, code, wParam, lParam);

        _lastInput = Environment.TickCount64;
        if (!_locked) return CallNextHookEx(_ms, code, wParam, lParam);
        if ((int)wParam is 0x201 or 0x204 or 0x207 or 0x20B) _ui.InvokeAsync(Alarm);
        return 1;
    }

    private void Alarm() => Alarm(test: false);

    private void Alarm(bool test)
    {
        if (!test && (!_locked || !_cfg.Alarm)) return;
        if (!test && Environment.TickCount64 - _lockedAt < 1500) return;   // даём отпустить Predator + L
        _alarmUntil = Environment.TickCount64 + (test ? 2000 : 1000);
        if (_overlay != null) return;

        PlaySiren();

        _overlay = Overlay(new TextBlock
        {
            Text = "🙀 БРЫСЬ! 🙀", FontSize = 130, FontWeight = FontWeights.Black,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        });
        _overlay.Left = SystemParameters.VirtualScreenLeft;
        _overlay.Top = SystemParameters.VirtualScreenTop;
        _overlay.Width = SystemParameters.VirtualScreenWidth;
        _overlay.Height = SystemParameters.VirtualScreenHeight;
        _frame = 0;
        Flash();
        _overlay.Show();
        _flash.Start();
    }

    private void Flash()
    {
        if (_overlay == null) return;
        if (Environment.TickCount64 > _alarmUntil) { StopAlarm(); return; }
        Brush[] colors = { Brushes.Red, Brushes.Black, Brushes.White, Brushes.Black };
        _overlay.Background = colors[_frame % 4];
        ((TextBlock)_overlay.Content).Foreground = colors[(_frame + 2) % 4];
        _frame++;
    }

    private void StopAlarm()
    {
        if (_overlay == null) return;
        _flash.Stop();
        _player?.Dispose();
        _sound?.Dispose();
        _player = null;
        _sound = null;
        _overlay.Close();
        _overlay = null;
        if (_vol != null) { _vol.MasterVolumeLevelScalar = _oldVol; _vol.Mute = _oldMute; }
    }

    // окно поверх всех, без фокуса и невидимое для скриншотов агента
    private static Window Overlay(object content)
    {
        var w = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
            ShowInTaskbar = false, ShowActivated = false, Content = content
        };
        w.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(w).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000);
            SetWindowDisplayAffinity(h, 0x11);
        };
        return w;
    }

    // psht.wav рядом с exe, иначе генерируем визг
    private static WaveStream LoadSound()
    {
        var file = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "psht.wav");
        if (File.Exists(file))
        {
            try { return new WaveFileReader(file); }
            catch (Exception ex) { UiLog.Error("psht.wav", ex); }
        }

        const int rate = 44100;
        var pcm = new byte[rate * 2];
        for (int i = 0; i < rate; i++)
        {
            double t = (double)i / rate, k = (int)(t * 25) % 2 == 0 ? 1 : 1.35;
            double v = t < 0.6
                ? Math.Clamp((Math.Sin(2 * Math.PI * 2300 * k * t) + Math.Sin(2 * Math.PI * 2470 * k * t)) * 20, -1, 1)
                : 0;
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), (short)(v * 32767));
        }
        return new RawSourceWaveStream(new MemoryStream(pcm), new WaveFormat(rate, 16, 1));
    }

    // Сирена должна звучать из ноутбука, даже если звук по умолчанию ушёл на монитор по HDMI/DisplayPort.
    private static MMDevice Speakers()
    {
        var all = new MMDeviceEnumerator();
        foreach (var d in all.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            var key = PropertyKeys.PKEY_AudioEndpoint_FormFactor;
            if (d.Properties.Contains(key) && Convert.ToInt32(d.Properties[key].Value) == 1)   // 1 = Speakers
                return d;
        }
        return all.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    private void PlaySiren()
    {
        try
        {
            var device = Speakers();
            _vol = device.AudioEndpointVolume;
            (_oldVol, _oldMute) = (_vol.MasterVolumeLevelScalar, _vol.Mute);
            _vol.Mute = false;
            _vol.MasterVolumeLevelScalar = 1f;

            _sound = LoadSound();
            _player = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
            _player.Init(new LoopStream(_sound));
            // приложение может быть приглушено в микшере Windows отдельно от общей громкости
            var session = device.AudioSessionManager.SimpleAudioVolume;
            session.Mute = false;
            session.Volume = 1f;
            _player.Play();
            UiLog.Info($"Сирена: {device.FriendlyName}");
        }
        catch (Exception ex) { UiLog.Error("CatLock.Sound", ex); }
    }

    private sealed class LoopStream : WaveStream
    {
        private readonly WaveStream _src;
        public LoopStream(WaveStream src) => _src = src;
        public override WaveFormat WaveFormat => _src.WaveFormat;
        public override long Length => _src.Length;
        public override long Position { get => _src.Position; set => _src.Position = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = _src.Read(buffer, offset + total, count - total);
                if (read == 0)
                {
                    if (_src.Position == 0) break;   // пустой файл
                    _src.Position = 0;
                }
                total += read;
            }
            return total;
        }
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
