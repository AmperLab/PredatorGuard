using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PredatorGuard.Shared;

namespace PredatorGuard.UI;

/// <summary>Страница «Самотест» и общие заготовки для страниц, которые строятся кодом.</summary>
public partial class MainWindow
{
    private StackPanel? _selfTestPanel;

    private Brush MutedBrush => (Brush)FindResource("Muted");

    private TextBlock Muted(string text, Thickness margin) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = MutedBrush, Margin = margin };

    private StackPanel AddPage(string title, params UIElement[] cards)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 30, FontWeight = FontWeights.Light, Margin = new Thickness(0, 0, 0, 18) });
        foreach (var card in cards)
            panel.Children.Add(card);
        ((Panel)GeneralPanel.Parent).Children.Add(panel);
        return panel;
    }

    private Border Card(params UIElement[] content)
    {
        var stack = new StackPanel();
        foreach (var element in content)
            stack.Children.Add(element);
        return new Border { Style = (Style)FindResource("CardStyle"), Child = stack };
    }

    // ── Самотест ─────────────────────────────────────────────────────────────

    private void ShowSelfTest(bool visible)
    {
        if (_selfTestPanel is null)
        {
            if (!visible) return;
            _selfTestPanel = AddPage("Самотест", Card(
                Muted("Минута: 10 секунд простоя и 45 секунд полной нагрузки процессора. Проверяются мощность, температура, вентиляторы, " +
                      "лимиты и драйвер Intel DTT. Нужна зарядка. Закройте игры и тяжёлые программы: компьютер будет шуметь и греться.",
                    new Thickness(0, 0, 0, 16)),
                new TestView(_app.Client, TestKind.SelfTest, "Начать тест")));
        }
        _selfTestPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }
}
