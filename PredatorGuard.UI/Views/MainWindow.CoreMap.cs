using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PredatorGuard.Shared;

namespace PredatorGuard.UI;

/// <summary>Страница «Карта ядер»: схема кристалла, раскрашенная по результату теста.</summary>
public partial class MainWindow
{
    // Кристалл Raptor Lake 8P+16E — 23,8 × 10,8 мм; кластер E-ядер занимает примерно столько же места, сколько P-ядро
    private const double DieWidth = 640, DieHeight = 290;
    private const double UncoreWidth = 80, CoreWidth = 78, GpuWidth = 92;

    private StackPanel? _coreMapPanel;
    private readonly Canvas _die = new() { Width = DieWidth, Height = DieHeight, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _coreMapMode = new() { Width = 340, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14) };
    private List<CoreDto> _cores = new();

    private void ShowCoreMap(bool visible)
    {
        if (_coreMapPanel is null)
        {
            if (!visible) return;
            _coreMapPanel = BuildCoreMap();
        }
        _coreMapPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private StackPanel BuildCoreMap()
    {
        var view = new TestView(_app.Client, TestKind.CoreMap, "Снять карту");
        view.Updated += state =>
        {
            if (state.Status != TestStatus.Done)
                return;
            _cores = state.Cores;
            DrawDie();
        };

        _coreMapMode.Items.Add("Контакт: нагрев каждого ядра в одиночку");
        _coreMapMode.Items.Add("Температура под полной нагрузкой");
        _coreMapMode.SelectedIndex = 0;
        _coreMapMode.SelectionChanged += (_, _) => DrawDie();
        DrawDie();

        return AddPage("Карта ядер",
            Card(
                Muted("Около пяти минут: программа три раза по очереди греет каждое P-ядро и каждый кластер E-ядер на одной частоте и смотрит, " +
                      "где тепло уходит хуже. Красное место — вероятно, плохой контакт с радиатором. Закройте все программы: они сбивают замер.",
                    new Thickness(0, 0, 0, 16)),
                view),
            Card(
                _coreMapMode,
                new Viewbox { Child = _die, Stretch = Stretch.Uniform, MaxWidth = DieWidth, HorizontalAlignment = HorizontalAlignment.Left },
                Muted("Порядок блоков соответствует кристаллу. Места E-ядер и P6 подтверждены по взаимному нагреву, остальные P-ядра расставлены предположительно: Intel их не публикует. " +
                      "Какой из рядов верхний и как кристалл повёрнут относительно корпуса, неизвестно.",
                    new Thickness(0, 12, 0, 0))));
    }

    private void DrawDie()
    {
        _die.Children.Clear();
        AddBlock(0, 0, UncoreWidth, DieHeight, Color.FromRgb(0x3A, 0x3A, 0x37), "Uncore", "", Colors.Gray);
        AddBlock(DieWidth - GpuWidth, 0, GpuWidth, DieHeight, Color.FromRgb(0x3A, 0x3A, 0x37), "iGPU", "", Colors.Gray);

        bool contact = _coreMapMode.SelectedIndex != 1;
        double min = _cores.Count > 0 ? _cores.Min(c => c.LoadTemp) : 0;
        double span = _cores.Count > 0 ? Math.Max(10, _cores.Max(c => c.LoadTemp) - min) : 1;

        foreach (bool isP in new[] { true, false })
        {
            int columns = isP ? 4 : 2;
            double left = UncoreWidth + (isP ? 0 : 4 * CoreWidth);
            for (int column = 0; column < columns; column++)
            {
                for (int row = 0; row < 2; row++)
                {
                    var core = _cores.FirstOrDefault(c => c.IsPCore == isP && c.Column == column && c.Row == row);
                    double x = left + column * CoreWidth, y = row * DieHeight / 2;
                    if (core is null)
                    {
                        AddBlock(x, y, CoreWidth, DieHeight / 2, Color.FromRgb(0x44, 0x43, 0x3F), isP ? "P" : "E", "—", Colors.Gray);
                        continue;
                    }

                    double heat = contact ? (core.Ratio - 0.85) / 0.5 : (core.LoadTemp - min) / span;
                    AddBlock(x, y, CoreWidth, DieHeight / 2, Heat(heat), core.Name,
                        contact ? $"+{core.Rise:0.0} °C\n{(core.Ratio - 1) * 100:+0;-0;0} %" : $"{core.LoadTemp} °C", Colors.Black);
                }
            }
        }
    }

    private void AddBlock(double x, double y, double width, double height, Color fill, string name, string value, Color text)
    {
        var rect = new Rectangle
        {
            Width = width - 4, Height = height - 4, RadiusX = 6, RadiusY = 6, Fill = new SolidColorBrush(fill),
        };
        Canvas.SetLeft(rect, x + 2);
        Canvas.SetTop(rect, y + 2);
        _die.Children.Add(rect);

        var label = new StackPanel { Width = width, VerticalAlignment = VerticalAlignment.Center };
        var brush = new SolidColorBrush(text);
        label.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.Bold, Foreground = brush, HorizontalAlignment = HorizontalAlignment.Center });
        if (value.Length > 0)
            label.Children.Add(new TextBlock { Text = value, FontSize = 11, Foreground = brush, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
        var host = new Grid { Width = width, Height = height };
        host.Children.Add(label);
        Canvas.SetLeft(host, x);
        Canvas.SetTop(host, y);
        _die.Children.Add(host);
    }

    /// <summary>0 — синий, 1 — красный.</summary>
    private static Color Heat(double value)
    {
        Color[] stops =
        [
            Color.FromRgb(0x5A, 0xA2, 0xFF), Color.FromRgb(0x5F, 0xD8, 0x7A), Color.FromRgb(0xFF, 0xD6, 0x3A), Color.FromRgb(0xFF, 0x5B, 0x50),
        ];
        double position = Math.Clamp(value, 0, 1) * (stops.Length - 1);
        int index = Math.Min((int)position, stops.Length - 2);
        double t = position - index;
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * t);
        Color from = stops[index], to = stops[index + 1];
        return Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }
}
