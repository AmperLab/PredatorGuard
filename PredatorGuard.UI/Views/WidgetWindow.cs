using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using PredatorGuard.Shared;
using PredatorGuard.UI.Services;

namespace PredatorGuard.UI;

/// <summary>
/// Виджет в стиле гаджетов Windows 7: белый текст с тенью и тонкие индикаторы на прозрачном фоне.
/// Таймер работает только пока виджет показан.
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
    }

    private readonly DaemonClient _client;
    private readonly SystemSampler _sampler = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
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
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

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
        FontFamily = new FontFamily("Segoe UI"),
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

    private async System.Threading.Tasks.Task RefreshAsync()
    {
        if (_busy)
            return;

        _busy = true;
        try
        {
            var power = SystemSampler.GetPower();
            bool readGpu = (_cfg.ShowGpu || _cfg.ShowVram) && (power.OnAc || _cfg.GpuStatsOnBattery);
            var sample = _sampler.Read(readGpu);

            SensorsDto? sensors = null;
            if (_client.IsConnected && (_cfg.ShowCpu || _cfg.ShowGpu || _cfg.ShowFans))
            {
                try { sensors = await _client.GetAsync<SensorsDto>(IpcCommands.GetSensors); }
                catch { /* демон недоступен — покажем то, что есть */ }
            }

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

    private static void SetBar(Row row, double fraction)
    {
        if (row.Fill is not null)
            row.Fill.Width = row.Track * Math.Clamp(fraction, 0, 1);
    }

    private static string Temp(int? value) => value is null ? "—" : $"{value}°C";

    private void Update(Sample s, SensorsDto? sensors)
    {
        if (_rows.TryGetValue("cpu", out var cpu))
        {
            cpu.Value.Text = $"{s.CpuLoad:0} %   {Temp(sensors?.CpuTemp)}";
            SetBar(cpu, s.CpuLoad / 100.0);
        }

        if (_rows.TryGetValue("gpu", out var gpu))
        {
            int? temp = sensors?.GpuTemp ?? s.GpuTemp;
            string load = s.GpuLoad is null ? "— %" : $"{s.GpuLoad} %";
            gpu.Value.Text = $"{load}   {Temp(temp)}";
            SetBar(gpu, (s.GpuLoad ?? 0) / 100.0);
        }

        if (_rows.TryGetValue("ram", out var ram))
        {
            ram.Value.Text = $"{s.RamUsedGb:0.0} / {s.RamTotalGb:0.0} ГБ";
            SetBar(ram, s.RamTotalGb > 0 ? s.RamUsedGb / s.RamTotalGb : 0);
        }

        if (_rows.TryGetValue("vram", out var vram))
        {
            if (s.VramUsedGb is { } used && s.VramTotalGb is { } total && total > 0)
            {
                vram.Value.Text = $"{used:0.0} / {total:0.0} ГБ";
                SetBar(vram, used / total);
            }
            else
            {
                vram.Value.Text = "—";
                SetBar(vram, 0);
            }
        }

        if (_rows.TryGetValue("fans", out var fans))
        {
            string cpuRpm = sensors?.CpuFanRpm is { } c ? c.ToString() : "—";
            string gpuRpm = sensors?.GpuFanRpm is { } g ? g.ToString() : "—";
            fans.Value.Text = $"{cpuRpm} / {gpuRpm} RPM";
        }

        if (_rows.TryGetValue("bat", out var bat))
        {
            if (s.Power.BatteryPercent is { } percent)
            {
                bat.Value.Text = $"{percent} %{(s.Power.OnAc ? "  ⚡" : "")}";
                SetBar(bat, percent / 100.0);
            }
            else
            {
                bat.Value.Text = "—";
                SetBar(bat, 0);
            }
        }
    }
}
