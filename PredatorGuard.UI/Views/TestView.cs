using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PredatorGuard.Shared;
using PredatorGuard.UI.Services;

namespace PredatorGuard.UI;

/// <summary>
/// Кнопка запуска теста, ход и вывод. Сам тест идёт в демоне: пока элемент показан, раз в секунду спрашиваем о состоянии;
/// если страницу закрыть, тест продолжится.
/// </summary>
internal sealed class TestView : StackPanel
{
    private readonly DaemonClient _client;
    private readonly string _kind;
    private readonly string _startText;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Button _button;
    private readonly Button _report;
    private readonly ProgressBar _progress = new() { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 14, 0, 8) };
    private readonly TextBlock _live = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _title = new() { FontSize = 20, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 6) };
    private readonly StackPanel _findings = new();
    private bool _running, _busy;
    private string _reportPath = "";
    private string _error = "";

    /// <summary>Причина, по которой запускать нельзя; null — можно.</summary>
    public Func<string?>? Guard { get; set; }

    /// <summary>Тест только что закончился успешно.</summary>
    public event Action<TestDto>? Finished;

    /// <summary>Получено состояние теста.</summary>
    public event Action<TestDto>? Updated;

    public TestView(DaemonClient client, string kind, string startText)
    {
        _client = client;
        _kind = kind;
        _startText = startText;
        _button = new Button { Padding = new Thickness(18, 8, 18, 8), HorizontalAlignment = HorizontalAlignment.Left };
        _report = new Button
        {
            Content = "Открыть отчёт", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 12, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        _button.Click += async (_, _) => await ToggleAsync();
        _report.Click += (_, _) => OpenReport();
        _timer.Tick += async (_, _) => await RefreshAsync();
        foreach (UIElement element in new UIElement[] { _button, _progress, _live, _title, _findings, _report })
            Children.Add(element);
        Render(new TestDto { Kind = kind });

        // опрос только пока элемент на экране: другая страница, скрытое или закрытое окно его останавливают
        IsVisibleChanged += async (_, _) =>
        {
            _timer.IsEnabled = IsVisible;
            if (IsVisible)
                await RefreshAsync();
        };
    }

    private async Task ToggleAsync()
    {
        _error = "";
        try
        {
            if (!_running && Guard?.Invoke() is { } reason)
                throw new InvalidOperationException(reason);

            await _client.RequestAsync(_running ? IpcCommands.StopTest : IpcCommands.StartTest, new TestRequestDto { Kind = _kind });
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_busy)
            return;

        _busy = true;
        try
        {
            bool wasRunning = _running;
            var state = await _client.GetAsync<TestDto>(IpcCommands.GetTest, new TestRequestDto { Kind = _kind });
            Render(state);
            Updated?.Invoke(state);
            if (wasRunning && state.Status == TestStatus.Done)
                Finished?.Invoke(state);
        }
        catch (Exception ex)
        {
            ShowLive(ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private void ShowLive(string text)
    {
        _live.Text = text;
        _live.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Render(TestDto state)
    {
        _running = state.Status == TestStatus.Running;
        _button.Content = _running ? "Остановить" : _startText;
        _progress.Visibility = _running ? Visibility.Visible : Visibility.Collapsed;
        _progress.Value = state.Progress;

        if (!_running)
            ShowLive(_error);
        else if (state.Progress == 0)
            ShowLive(state.Stage);
        else
            ShowLive($"{state.Stage} · {state.Watts:0} Вт, {state.Temp} °C{(state.FanRpm is { } rpm ? $", {rpm} об/мин" : "")}");

        _title.Text = state.Title;
        _title.Foreground = LevelBrush(state.Level);
        _title.Visibility = state.Title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _findings.Children.Clear();
        foreach (var finding in state.Findings)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(new TextBlock
            {
                Text = LevelMark(finding.Level), Width = 24, Foreground = LevelBrush(finding.Level), FontWeight = FontWeights.Bold,
            });
            row.Children.Add(new TextBlock { Text = finding.Text, TextWrapping = TextWrapping.Wrap });
            _findings.Children.Add(row);
        }

        _reportPath = state.ReportPath;
        _report.Visibility = state.ReportPath.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string LevelMark(string level) => level switch
    {
        TestLevel.Ok => "✓",
        TestLevel.Warn => "!",
        TestLevel.Bad => "✕",
        _ => "•",
    };

    private static Brush LevelBrush(string level) => new SolidColorBrush(level switch
    {
        TestLevel.Ok => Color.FromRgb(0x4C, 0xD9, 0x64),
        TestLevel.Warn => Color.FromRgb(0xFF, 0xD6, 0x0A),
        TestLevel.Bad => Color.FromRgb(0xFF, 0x5B, 0x50),
        _ => Color.FromRgb(0xA6, 0xA3, 0x9A),
    });

    private void OpenReport()
    {
        try
        {
            var start = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
            start.ArgumentList.Add(_reportPath);
            Process.Start(start);
        }
        catch (Exception ex)
        {
            ShowLive(ex.Message);
        }
    }
}
