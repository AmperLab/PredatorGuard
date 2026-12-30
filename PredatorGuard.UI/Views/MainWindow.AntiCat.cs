using System.Threading;
using System.Windows;
using System.Windows.Controls;
using PredatorGuard.UI.Services;

namespace PredatorGuard.UI;

public partial class MainWindow
{
    private StackPanel? _antiCatPanel;

    private void ShowAntiCat(bool visible)
    {
        if (_antiCatPanel == null)
        {
            if (!visible) return;
            _antiCatPanel = BuildAntiCat();
            ((Panel)GeneralPanel.Parent).Children.Add(_antiCatPanel);
        }
        _antiCatPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static StackPanel BuildAntiCat()
    {
        var cfg = CatLockConfig.Load();
        var panel = new StackPanel();
        var title = new TextBlock { Text = "Анти-кот", FontSize = 24, Margin = new Thickness(0, 0, 0, 16) };
        var enabled = new CheckBox { Content = "Блокировать клавиатуру и мышь, когда я не трогаю ПК", IsChecked = cfg.Enabled };
        var label = new TextBlock { Margin = new Thickness(0, 16, 0, 6) };
        var minutes = new Slider { Minimum = 1, Maximum = 30, Value = cfg.Minutes, TickFrequency = 1,
            IsSnapToTickEnabled = true, Width = 320, HorizontalAlignment = HorizontalAlignment.Left };
        var alarm = new CheckBox { Content = "Сирена и вспышки при нажатии", IsChecked = cfg.Alarm, Margin = new Thickness(0, 16, 0, 0) };
        var now = new Button { Content = "Заблокировать через 3 секунды", Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 20, 0, 12), HorizontalAlignment = HorizontalAlignment.Left };
        var hint = new TextBlock { Text = "Быстрая блокировка: Predator + L. Разблокировка: LCtrl + RShift + Q + P. Настройки этой вкладки применяются сразу.",
            TextWrapping = TextWrapping.Wrap };

        void Apply()
        {
            cfg.Enabled = enabled.IsChecked == true;
            cfg.Minutes = (int)minutes.Value;
            cfg.Alarm = alarm.IsChecked == true;
            label.Text = $"Блокировать после простоя: {cfg.Minutes} мин";
            cfg.Save();
        }

        Apply();
        enabled.Click += (_, _) => Apply();
        alarm.Click += (_, _) => Apply();
        minutes.ValueChanged += (_, _) => Apply();
        now.Click += (_, _) =>
        {
            if (EventWaitHandle.TryOpenExisting(CatLock.LockEventName, out var e))
                using (e) e.Set();
            else
                hint.Text = "Агент PredatorGuard не запущен — запусти приложение без параметров.";
        };

        var test = new Button { Content = "Проверить сирену", Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 0, 0, 12), HorizontalAlignment = HorizontalAlignment.Left };
        test.Click += (_, _) =>
        {
            if (EventWaitHandle.TryOpenExisting(CatLock.TestEventName, out var e))
                using (e) e.Set();
            else
                hint.Text = "Агент PredatorGuard не запущен или запущена старая версия.";
        };

        foreach (UIElement el in new UIElement[] { title, enabled, label, minutes, alarm, now, test, hint })
            panel.Children.Add(el);
        return panel;
    }
}
