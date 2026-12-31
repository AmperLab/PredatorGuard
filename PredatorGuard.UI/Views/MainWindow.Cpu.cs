using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PredatorGuard.Shared;

namespace PredatorGuard.UI;

/// <summary>Карточка «Процессор» на странице производительного режима: заводские значения, автоподстройка, отставание.</summary>
public partial class MainWindow
{
    private const string CpuPage = "Performance";

    private Border? _cpuCard;
    private readonly TextBlock _cpuCurrent = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 14) };
    private readonly StackPanel _cpuStats = new() { Margin = new Thickness(0, 18, 0, 0) };
    private bool _limitsAdjustable;

    private void ShowCpuCard(bool visible)
    {
        if (_cpuCard is null)
        {
            if (!visible) return;
            _cpuCard = BuildCpuCard();
            ProfilePanel.Children.Insert(2, _cpuCard);   // сразу под названием режима
        }
        _cpuCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
            _ = RefreshCpuAsync();
    }

    private Border BuildCpuCard()
    {
        var tune = new TestView(_app.Client, TestKind.Tune, "Автоподстройка")
        {
            Guard = () =>
                _active != CpuPage ? "Сначала включите этот режим кнопкой сверху."
                : !_limitsAdjustable ? "Лимиты заблокированы до перезагрузки. Выполните от администратора " +
                                       "«PredatorGuard.exe --install -p performance --no-lock» и перезагрузитесь."
                : null,
        };
        tune.Finished += async _ => await RefreshCpuAsync();

        var factory = new Button
        {
            Content = "Заводские значения", Padding = new Thickness(18, 8, 18, 8),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10),
        };
        factory.Click += async (_, _) => await ResetCpuAsync();

        return Card(
            new TextBlock { Text = "Процессор", Style = (Style)FindResource("H2") },
            _cpuCurrent,
            factory,
            tune,
            Muted("Автоподстройка занимает 4–7 минут. Она ищет мощность и частоту, при которых процессор держится около 90 °C " +
                  "с текущими настройками вентиляторов. Сначала выберите вентиляторам нужный режим и сохраните.", new Thickness(0, 10, 0, 0)),
            _cpuStats);
    }

    private async Task ResetCpuAsync()
    {
        try
        {
            await _app.Client.RequestAsync(IpcCommands.FactoryCpu, new SetProfileDto { Profile = CpuPage });
            await RefreshCpuAsync();
            SaveStatus.Text = "Заводские значения процессора применены.";
        }
        catch (Exception ex)
        {
            SaveStatus.Text = "Ошибка: " + ex.Message;
        }
    }

    private async Task RefreshCpuAsync()
    {
        try
        {
            var state = await _app.Client.GetAsync<StateDto>(IpcCommands.GetState);
            var settings = await _app.Client.GetAsync<AppSettings>(IpcCommands.GetSettings);
            _limitsAdjustable = state.LimitsAdjustable;
            var cfg = settings.GetProfile(CpuPage);
            _s.GetProfile(CpuPage).CopyCpuFrom(cfg);
            RenderCpu(cfg);
        }
        catch (Exception ex)
        {
            _cpuCurrent.Text = ex.Message;
        }
    }

    private void RenderCpu(ProfileConfig cfg)
    {
        string power = !_limitsAdjustable ? "мощность задана при установке и заблокирована до перезагрузки"
            : cfg.CpuPl1Watts is { } pl1 ? $"мощность {pl1} Вт, кратковременно {cfg.CpuPl2Watts ?? pl1} Вт"
            : "мощность заводская";
        string frequency = cfg.CpuMaxMhz switch
        {
            null => "частота по умолчанию программы",
            0 => "частота не ограничена",
            { } mhz => $"частота до {mhz} МГц",
        };
        _cpuCurrent.Text = $"Сейчас: {power}, {frequency}.";

        _cpuStats.Children.Clear();
        _cpuStats.Children.Add(new TextBlock { Text = "Отставание от заводских значений", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        if (cfg.Tune is not { } tune)
        {
            _cpuStats.Children.Add(Muted("Данных пока нет: их соберёт автоподстройка.", new Thickness(0)));
            return;
        }

        AddStat("Скорость под полной нагрузкой", tune.SpeedPercent, $"{tune.SpeedPercent:0} % от заводской");
        AddStat("Мощность", 100.0 * tune.Watts / Math.Max(1, tune.FactoryWatts), $"{tune.Watts} из {tune.FactoryWatts} Вт");
        _cpuStats.Children.Add(Muted(
            $"Замер {tune.When}: {tune.Temp} °C при {tune.FanRpm} об/мин" +
            $"{(tune.MaxMhz > 0 ? $", одно ядро до {tune.MaxMhz} МГц" : "")}. Скорость сравнивается с этим же процессором на заводской мощности, " +
            "пока он не успел нагреться. Для сравнения: исправная PHN16-72 с i9-14900HX в обзоре LaptopMedia держала 113 Вт при 84 °C.",
            new Thickness(0, 6, 0, 0)));
    }

    private void AddStat(string name, double percent, string value)
    {
        var header = new DockPanel();
        var right = new TextBlock { Text = value };
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        header.Children.Add(new TextBlock { Text = name });
        _cpuStats.Children.Add(header);
        _cpuStats.Children.Add(new ProgressBar
        {
            Height = 6, Minimum = 0, Maximum = 100, Value = Math.Clamp(percent, 0, 100), Margin = new Thickness(0, 4, 0, 10),
        });
    }
}
