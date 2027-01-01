using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using PredatorGuard.Shared;
using PredatorGuard.UI.Services;

namespace PredatorGuard.UI;

/// <summary>
/// Виджет в стиле гаджетов Windows 7: белый текст с тенью и тонкие индикаторы на прозрачном фоне.
/// Таймер работает только пока виджет виден: при заблокированном экране он стоит, от батареи тикает вдвое реже.
/// Показатели собираются в фоне, а строка перерисовывается, только если её значение изменилось.
/// </summary>
public sealed class WidgetWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const double BaseWidth = 210;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

    private sealed class Row
    {
        public TextBlock Value = new();
        public Border? Fill;
        public double Track;
        private (int, int) _shown = (int.MinValue, int.MinValue);

        /// <summary>true — значение новое, строку нужно обновить.</summary>
        public bool Changed(int a, int b = 0)
        {
            if (_shown == (a, b))
                return false;
            _shown = (a, b);
            return true;
        }
    }

    private static readonly FontFamily Font = new("Segoe UI");
    private static readonly TimeSpan AcInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BatteryInterval = TimeSpan.FromSeconds(2);

    private readonly DaemonClient _client;
    private readonly SystemSampler _sampler = new();
    private readonly DispatcherTimer _timer = new() { Interval = AcInterval };
    private readonly Func<Task<(Sample, SensorsDto?)>> _collect;
    private readonly StackPanel _stack = new();
    private readonly Dictionary<string, Row> _rows = new();
    private readonly DropShadowEffect _shadow = new() { Color = Colors.Black, BlurRadius = 4, ShadowDepth = 1, Opacity = 0.9 };
    private WidgetSettings _cfg = new();
    private string _mode = "";
    private bool _busy;

    public event Action<double, double>? PositionChanged;

    public WidgetWindow(DaemonClient client)
    {
        _client = client;
        _shadow.Freeze();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // почти прозрачная подложка (альфа 1), чтобы окно ловило мышь для перетаскивания
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            Padding = new Thickness(12, 10, 12, 4),
            Child = _stack,
        };

        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SourceInitialized += (_, _) => ApplyExStyle();
        MouseLeftButtonDown += (_, _) =>
        {
            if (_cfg.Locked)
                return;
            try { DragMove(); } catch { /* кнопку уже отпустили */ }
            PositionChanged?.Invoke(Left, Top);
        };
        _collect = CollectAsync;
        _timer.Tick += async (_, _) => await RefreshAsync();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        Closed += (_, _) =>
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;   // статическое событие держало бы окно в памяти
            _timer.Stop();
        };
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
            _timer.Stop();
        else if (e.Reason == SessionSwitchReason.SessionUnlock && IsVisible)
            _timer.Start();
    });

    public void SetMode(string profile)
    {
        _mode = profile;
        if (_rows.TryGetValue("mode", out var row))
            row.Value.Text = ProfileNames.Title(profile);
    }

    public void Configure(WidgetSettings cfg)
    {
        _cfg = cfg;
        Rebuild();

        // сохранённая позиция могла остаться на отключённом мониторе — тогда берём позицию по умолчанию
        if (cfg.Left >= 0 && cfg.Top >= 0
            && cfg.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50
            && cfg.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50)
        {
            Left = cfg.Left;
            Top = cfg.Top;
        }
        else
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - BaseWidth * cfg.Scale - 40;
            Top = area.Top + 40;
        }

        ApplyExStyle();
        _timer.Start();
        _ = RefreshAsync();
    }

    public void StopAndHide()
    {
        _timer.Stop();
        Hide();
    }

    private void ApplyExStyle()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        int ex = GetWindowLong(handle, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        ex = _cfg.Locked ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
        SetWindowLong(handle, GWL_EXSTYLE, ex);
    }

    // ── Построение ───────────────────────────────────────────────────────────

    private TextBlock MakeText(string text, double size, FontWeight weight) => new()
    {
        Text = text,
        FontFamily = Font,
        FontSize = size,
        FontWeight = weight,
        Foreground = Brushes.White,
        Effect = _shadow,
    };

    private void AddRow(string key, string label, bool withBar)
    {
        double scale = _cfg.Scale;
        double width = BaseWidth * scale;

        var grid = new Grid { Width = width, Margin = new Thickness(0, 0, 0, 8 * scale) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var title = MakeText(label, 13 * scale, FontWeights.SemiBold);
        Grid.SetColumn(title, 0);
        var value = MakeText("—", 13 * scale, FontWeights.Normal);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(value, 1);
        grid.Children.Add(title);
        grid.Children.Add(value);

        var row = new Row { Value = value, Track = width };
        if (withBar)
        {
            var host = new Grid { Height = 3 * scale, Margin = new Thickness(0, 3 * scale, 0, 0) };
            Grid.SetRow(host, 1);
            Grid.SetColumnSpan(host, 2);
            host.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(1.5),
            });
            var fill = new Border
            {
                Background = Brushes.White,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 0,
            };
            host.Children.Add(fill);
            row.Fill = fill;
            grid.Children.Add(host);
        }

        _rows[key] = row;
        _stack.Children.Add(grid);
    }

    private void Rebuild()
    {
        _stack.Children.Clear();
        _rows.Clear();

        if (_cfg.ShowMode) AddRow("mode", "Режим", false);
        if (_cfg.ShowCpu) AddRow("cpu", "CPU", true);
        if (_cfg.ShowGpu) AddRow("gpu", "GPU", true);
        if (_cfg.ShowRam) AddRow("ram", "RAM", true);
        if (_cfg.ShowVram) AddRow("vram", "VRAM", true);
        if (_cfg.ShowFans) AddRow("fans", "Вентиляторы", false);
        if (_cfg.ShowBattery) AddRow("bat", "Батарея", true);

        if (_rows.TryGetValue("mode", out var mode) && _mode.Length > 0)
            mode.Value.Text = ProfileNames.Title(_mode);
    }

    // ── Обновление ───────────────────────────────────────────────────────────

    private async Task RefreshAsync()
    {
        if (_busy)
            return;

        _busy = true;
        try
        {
            // не в потоке интерфейса: он же принимает нажатия клавиш для подсветки
            var (sample, sensors) = await Task.Run(_collect);
            var interval = sample.Power.OnAc ? AcInterval : BatteryInterval;
            if (_timer.Interval != interval)
                _timer.Interval = interval;
            Update(sample, sensors);
        }
        catch
        {
            // виджет не должен ронять приложение
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task<(Sample, SensorsDto?)> CollectAsync()
    {
        var cfg = _cfg;
        bool readGpu = (cfg.ShowGpu || cfg.ShowVram) && (cfg.GpuStatsOnBattery || SystemSampler.GetPower().OnAc);
        var sample = _sampler.Read(readGpu);

        SensorsDto? sensors = null;
        if (_client.IsConnected && (cfg.ShowCpu || cfg.ShowGpu || cfg.ShowFans))
        {
            var request = new SensorsRequestDto
            {
                GpuTemp = cfg.ShowGpu && sample.GpuTemp is null && !sample.GpuAsleep,
                Fans = cfg.ShowFans,
            };
            try { sensors = await _client.GetAsync<SensorsDto>(IpcCommands.GetSensors, request); }
            catch { /* демон недоступен — покажем то, что есть */ }
        }
        return (sample, sensors);
    }

    private static void SetBar(Row row, double fraction)
    {
        if (row.Fill is not null)
            row.Fill.Width = row.Track * Math.Clamp(fraction, 0, 1);
    }

    private static string Temp(int value) => value < 0 ? "—" : $"{value}°C";

    private static string Number(int value) => value < 0 ? "—" : value.ToString();

    private static int Tenths(double value) => (int)Math.Round(value * 10);

    private void Update(in Sample s, SensorsDto? sensors)
    {
        // −1 — нет данных, −2 — видеокарта спит
        if (_rows.TryGetValue("cpu", out var cpu))
        {
            int load = (int)Math.Round(s.CpuLoad), temp = sensors?.CpuTemp ?? -1;
            if (cpu.Changed(load, temp))
            {
                cpu.Value.Text = $"{load} %   {Temp(temp)}";
                SetBar(cpu, load / 100.0);
            }
        }

        if (_rows.TryGetValue("gpu", out var gpu))
        {
            int load = s.GpuAsleep ? -2 : s.GpuLoad ?? -1, temp = s.GpuTemp ?? sensors?.GpuTemp ?? -1;
            if (gpu.Changed(load, temp))
            {
                gpu.Value.Text = load == -2 ? "спит" : $"{Number(load)} %   {Temp(temp)}";
                SetBar(gpu, load / 100.0);
            }
        }

        if (_rows.TryGetValue("ram", out var ram))
            ShowMemory(ram, s.RamUsedGb, s.RamTotalGb);

        if (_rows.TryGetValue("vram", out var vram))
            ShowMemory(vram, s.VramUsedGb ?? 0, s.VramTotalGb ?? 0);

        if (_rows.TryGetValue("fans", out var fans))
        {
            int cpuRpm = sensors?.CpuFanRpm ?? -1, gpuRpm = sensors?.GpuFanRpm ?? -1;
            if (fans.Changed(cpuRpm, gpuRpm))
                fans.Value.Text = $"{Number(cpuRpm)} / {Number(gpuRpm)} RPM";
        }

        if (_rows.TryGetValue("bat", out var bat))
        {
            int percent = s.Power.BatteryPercent ?? -1;
            if (bat.Changed(percent, s.Power.OnAc ? 1 : 0))
            {
                bat.Value.Text = percent < 0 ? "—" : $"{percent} %{(s.Power.OnAc ? "  ⚡" : "")}";
                SetBar(bat, percent / 100.0);
            }
        }
    }

    private static void ShowMemory(Row row, double used, double total)
    {
        if (!row.Changed(Tenths(used), Tenths(total)))
            return;
        row.Value.Text = total > 0 ? $"{used:0.0} / {total:0.0} ГБ" : "—";
        SetBar(row, total > 0 ? used / total : 0);
    }
}
