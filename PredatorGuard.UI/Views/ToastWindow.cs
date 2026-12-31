using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using PredatorGuard.Shared;

namespace PredatorGuard.UI;

/// <summary>Всплывающее уведомление о смене режима: название, источник и краткая сводка настроек.</summary>
public sealed class ToastWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

    private readonly TextBlock _caption = new();
    private readonly TextBlock _title = new();
    private readonly Border _accentBar = new();
    private readonly StackPanel _lines = new();
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(3.6) };

    public ToastWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = 0;

        _caption.FontSize = 11;
        _caption.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xA3, 0x9A));
        _title.FontSize = 24;
        _title.FontWeight = FontWeights.Light;
        _lines.Margin = new Thickness(0, 8, 0, 0);

        var content = new StackPanel { Margin = new Thickness(18, 14, 22, 16), MinWidth = 250 };
        content.Children.Add(_caption);
        content.Children.Add(_title);
        content.Children.Add(_lines);

        _accentBar.Width = 4;
        _accentBar.HorizontalAlignment = HorizontalAlignment.Left;
        _accentBar.CornerRadius = new CornerRadius(12, 0, 0, 12);

        var card = new Grid();
        card.Children.Add(content);
        card.Children.Add(_accentBar);

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x30, 0x30, 0x2E)),
            CornerRadius = new CornerRadius(12),
            Child = card,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55 },
            Margin = new Thickness(14),
        };
        Content = border;

        SourceInitialized += (_, _) =>
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(handle, GWL_EXSTYLE);
            SetWindowLong(handle, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        };
        SizeChanged += (_, _) => PositionBottomRight();
        _hideTimer.Tick += (_, _) => FadeOut();
    }

    private static Color AccentFor(string profile) => profile switch
    {
        "Eco" => Color.FromRgb(0x4C, 0xD9, 0x64),
        "Quiet" => Color.FromRgb(0x4D, 0xA3, 0xFF),
        "Balanced" => Color.FromRgb(0xFF, 0xD6, 0x0A),
        "Performance" => Color.FromRgb(0xC9, 0xA6, 0x6B),
        "Turbo" => Color.FromRgb(0xFF, 0x3B, 0x30),
        _ => Color.FromRgb(0xD9, 0x77, 0x57),
    };

    private static string SourceText(string source) => source switch
    {
        "key" => "РЕЖИМ · КНОПКА",
        "ac" => "РЕЖИМ · ПИТАНИЕ ОТ СЕТИ",
        "battery" => "РЕЖИМ · ПИТАНИЕ ОТ БАТАРЕИ",
        "ui" => "РЕЖИМ · ИЗ ПРИЛОЖЕНИЯ",
        "limit" => "ВНИМАНИЕ · МОЩНОСТЬ CPU",
        _ => "РЕЖИМ",
    };

    public void ShowToast(ProfileChangedDto dto)
    {
        var accent = AccentFor(dto.Profile);
        _caption.Text = SourceText(dto.Source);
        _title.Text = ProfileNames.Title(dto.Profile);
        _title.Foreground = new SolidColorBrush(accent);
        _accentBar.Background = new SolidColorBrush(accent);

        _lines.Children.Clear();
        foreach (string line in dto.Lines)
        {
            _lines.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0xCE, 0xC4)),
                Margin = new Thickness(0, 2, 0, 0),
            });
        }

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        PositionBottomRight();

        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void FadeOut()
    {
        _hideTimer.Stop();
        var animation = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
        animation.Completed += (_, _) =>
        {
            if (Opacity <= 0.01)
                Hide();
        };
        BeginAnimation(OpacityProperty, animation);
    }

    private void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 8;
        Top = area.Bottom - ActualHeight - 8;
    }
}
