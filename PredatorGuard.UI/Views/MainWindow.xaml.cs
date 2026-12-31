using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PredatorGuard.Shared;
using PredatorGuard.UI.Services;

namespace PredatorGuard.UI;

public partial class MainWindow : Window
{
    private static readonly (string Key, string Title)[] LightModes =
    [
        ("Static", "Статика (цвет по зонам)"),
        ("Breath", "Дыхание"),
        ("Neon", "Неон"),
        ("Wave", "Волна"),
        ("Shifting", "Смена цвета"),
        ("Zoom", "Зум"),
        ("Animation", "Анимация (из кода)"),
    ];

    private readonly App _app = (App)Application.Current;
    private AppSettings _s = new();

    private string _page = "Performance";   // имя профиля либо "general" / "widget"
    private string _active = "";
    private bool _loading = true;
    private bool _rebuildingNav;

    private readonly Color[] _colors = new Color[5];   // 4 зоны + цвет эффекта
    private readonly Button[] _swatches = new Button[5];
    private int _selected;
    private readonly Dictionary<string, CheckBox> _cycleBoxes = new();
    private bool _autostartLoaded;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // Тёмный заголовок окна; цвет фона заголовка (35) есть только в Windows 11, на 10 вызов просто игнорируется
    private void DarkTitleBar()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int dark = 1, caption = 0x00242626;   // COLORREF 0x00BBGGRR = #262624
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
    }

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DarkTitleBar();
        BuildStaticUi();
        WireEvents();
        _loading = false;
        SetSettings(_app.Settings);
        SetConnection(_app.Client.IsConnected);
    }

    // ── Построение статичных элементов ───────────────────────────────────────

    private void BuildStaticUi()
    {
        foreach (var mode in LightModes)
            LightMode.Items.Add(mode.Title);

        LightDirection.Items.Add("→ вправо");
        LightDirection.Items.Add("← влево");

        CpuCurve.LineColor = Color.FromRgb(0xD9, 0x77, 0x57);
        GpuCurve.LineColor = Color.FromRgb(0xC9, 0xA6, 0x6B);

        AcProfileBox.Items.Add("— не переключать —");
        DcProfileBox.Items.Add("— не переключать —");
        foreach (string name in ProfileNames.All)
        {
            AcProfileBox.Items.Add(ProfileNames.Title(name));
            DcProfileBox.Items.Add(ProfileNames.Title(name));
        }

        for (int i = 0; i < 5; i++)
        {
            int index = i;
            var button = new Button
            {
                Width = 64,
                Height = 38,
                Margin = new Thickness(0, 0, 10, 0),
                Padding = new Thickness(0),
                Content = i < 4 ? $"Зона {i + 1}" : "Эффект",
                BorderThickness = new Thickness(1),
            };
            button.Click += (_, _) => SelectSwatch(index);
            _swatches[i] = button;
            SwatchRow.Children.Add(button);
        }

        foreach (string name in ProfileNames.All)
        {
            var box = new CheckBox { Content = ProfileNames.Title(name), Margin = new Thickness(0, 0, 18, 0) };
            _cycleBoxes[name] = box;
            CycleBox.Children.Add(box);
        }
    }

    private void WireEvents()
    {
        NavList.SelectionChanged += (_, _) => OnNavChanged();

        LightEnabled.Click += (_, _) => UpdateLightUi();
        LightMode.SelectionChanged += (_, _) => { if (!_loading) UpdateLightUi(); };
        LightBrightness.ValueChanged += (_, _) => LightBrightnessText.Text = $"{(int)LightBrightness.Value} %";
        LightSpeed.ValueChanged += (_, _) => LightSpeedText.Text = $"{(int)LightSpeed.Value}";

        SliderR.ValueChanged += (_, _) => OnRgbChanged();
        SliderG.ValueChanged += (_, _) => OnRgbChanged();
        SliderB.ValueChanged += (_, _) => OnRgbChanged();
        HexBox.LostFocus += (_, _) => OnHexEntered();
        HexBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) OnHexEntered(); };
        AllZonesButton.Click += (_, _) =>
        {
            for (int i = 0; i < 4; i++) _colors[i] = _colors[_selected < 4 ? _selected : 0];
            RefreshSwatches();
        };

        FanAuto.Click += (_, _) => UpdateFanUi();
        FanTurbo.Click += (_, _) => UpdateFanUi();
        FanFixed.Click += (_, _) => UpdateFanUi();
        FanCurve.Click += (_, _) => UpdateFanUi();
        FixedCpu.ValueChanged += (_, _) => FixedCpuText.Text = $"{(int)FixedCpu.Value} %";
        FixedGpu.ValueChanged += (_, _) => FixedGpuText.Text = $"{(int)FixedGpu.Value} %";

        WidgetScale.ValueChanged += (_, _) => WidgetScaleText.Text = $"{WidgetScale.Value:0.0}×";

        LightAnimation.SelectionChanged += (_, _) => OnAnimationPicked();
        PreviewButton.Click += async (_, _) => await PreviewAsync();
        ActivateButton.Click += async (_, _) => await ActivateAsync();
        SaveButton.Click += async (_, _) => await SaveAsync();
    }

    // ── Навигация ────────────────────────────────────────────────────────────

    private void RebuildNav()
    {
        _rebuildingNav = true;
        NavList.Items.Clear();

        foreach (string name in ProfileNames.All)
        {
            if (name == "Turbo" && !_s.AllowTurbo)
                continue;
            NavList.Items.Add(new ListBoxItem { Content = ProfileNames.Title(name), Tag = name });
        }
        NavList.Items.Add(new ListBoxItem { Content = "Общие", Tag = "general", Margin = new Thickness(0, 14, 0, 0) });
        NavList.Items.Add(new ListBoxItem { Content = "Виджет", Tag = "widget" });
        NavList.Items.Add(new ListBoxItem { Content = "Анти-кот", Tag = "anticat" });
        NavList.Items.Add(new ListBoxItem { Content = "Самотест", Tag = "selftest" });
        NavList.Items.Add(new ListBoxItem { Content = "Карта ядер", Tag = "coremap" });

        ListBoxItem? selected = NavList.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string)i.Tag == _page)
                                ?? NavList.Items.OfType<ListBoxItem>().FirstOrDefault();
        NavList.SelectedItem = selected;
        _page = selected is null ? "Performance" : (string)selected.Tag;
        _rebuildingNav = false;
    }

    private void OnNavChanged()
    {
        if (_rebuildingNav || _loading || NavList.SelectedItem is not ListBoxItem item)
            return;

        CommitPage();
        _page = (string)item.Tag;
        ShowPage();
    }

    private bool IsProfilePage => _page is not ("general" or "widget" or "anticat" or "selftest" or "coremap");

    private void ShowPage()
    {
        ProfilePanel.Visibility = IsProfilePage ? Visibility.Visible : Visibility.Collapsed;
        GeneralPanel.Visibility = _page == "general" ? Visibility.Visible : Visibility.Collapsed;
        WidgetPanel.Visibility = _page == "widget" ? Visibility.Visible : Visibility.Collapsed;

        ShowAntiCat(_page == "anticat");
        ShowSelfTest(_page == "selftest");
        ShowCoreMap(_page == "coremap");
        ShowCpuCard(_page == CpuPage);

        _loading = true;
        if (IsProfilePage) LoadProfileUi(_page);
        else if (_page == "general") LoadGeneralUi();
        else if (_page == "widget") LoadWidgetUi();
        _loading = false;

        UpdateLightUi();
        UpdateFanUi();
        UpdateActiveText();
    }

    // ── Публичный интерфейс для App ──────────────────────────────────────────

    private void RefreshAnimationList()
    {
        bool wasLoading = _loading;
        _loading = true;
        LightAnimation.Items.Clear();
        foreach (var animation in _app.Animations)
            LightAnimation.Items.Add(animation.Title);
        _loading = wasLoading;
    }

    private AnimationInfoDto? SelectedAnimation =>
        LightAnimation.SelectedIndex >= 0 && LightAnimation.SelectedIndex < _app.Animations.Count
            ? _app.Animations[LightAnimation.SelectedIndex]
            : null;

    private void OnAnimationPicked()
    {
        if (_loading)
            return;

        var info = SelectedAnimation;
        AnimDescription.Text = info?.Description ?? "";
        AnimParams.Text = info is null ? "" : FormatParams(info.Parameters);
    }

    private static string FormatParams(Dictionary<string, string> parameters) =>
        string.Join("; ", parameters.Select(p => $"{p.Key}={p.Value}"));

    private static Dictionary<string, string> ParseParams(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in text.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            string key = part[..eq].Trim();
            string value = part[(eq + 1)..].Trim();
            if (key.Length > 0)
                result[key] = value;
        }
        return result;
    }

    public void SetSettings(AppSettings settings)
    {
        _s = settings;
        _loading = true;
        RefreshAnimationList();
        RebuildNav();
        _loading = false;
        ShowPage();
    }

    public void SetActiveProfile(string profile)
    {
        _active = profile;
        UpdateActiveText();
        UpdateStatus();
    }

    private bool _connected;

    public void SetConnection(bool connected)
    {
        _connected = connected;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        StatusText.Text = _connected
            ? $"Демон подключён\nСейчас: {(_active.Length > 0 ? ProfileNames.Title(_active) : "—")}"
            : "Демон не запущен.\nУстановка: PredatorGuard.exe --install";
        SaveButton.IsEnabled = _connected;
        ActivateButton.IsEnabled = _connected;
        PreviewButton.IsEnabled = _connected;
    }

    private void UpdateActiveText()
    {
        ProfileActiveText.Text = IsProfilePage && _page == _active ? "● Сейчас активен" : "";
    }

    // ── Профиль: загрузка/сохранение значений ───────────────────────────────

    private static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Colors.White; }
    }

    private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private void LoadProfileUi(string name)
    {
        var cfg = _s.GetProfile(name);
        ProfileTitle.Text = ProfileNames.Title(name);

        var light = cfg.Lighting;
        LightEnabled.IsChecked = light.Enabled;
        LightMode.SelectedIndex = Math.Max(0, Array.FindIndex(LightModes, m => m.Key == light.Mode));
        LightBrightness.Value = light.Brightness;
        LightBrightnessText.Text = $"{light.Brightness} %";
        LightSpeed.Value = light.Speed;
        LightSpeedText.Text = $"{light.Speed}";
        LightDirection.SelectedIndex = Math.Clamp(light.Direction, 1, 2) - 1;

        for (int i = 0; i < 4; i++)
            _colors[i] = ParseColor(light.Zones[i]);
        _colors[4] = ParseColor(light.EffectColor);

        int animIndex = _app.Animations.FindIndex(a => a.Name.Equals(light.Animation, StringComparison.OrdinalIgnoreCase));
        LightAnimation.SelectedIndex = animIndex;
        var animInfo = animIndex >= 0 ? _app.Animations[animIndex] : null;
        AnimDescription.Text = animInfo?.Description ?? "";
        AnimParams.Text = light.AnimationParams.Count > 0
            ? FormatParams(light.AnimationParams)
            : animInfo is null ? "" : FormatParams(animInfo.Parameters);

        var fans = cfg.Fans;
        FanAuto.IsChecked = fans.Mode == "Auto";
        FanTurbo.IsChecked = fans.Mode == "Turbo";
        FanFixed.IsChecked = fans.Mode == "Fixed";
        FanCurve.IsChecked = fans.Mode == "Curve";
        FixedCpu.Value = fans.FixedCpu;
        FixedGpu.Value = fans.FixedGpu;
        FixedCpuText.Text = $"{fans.FixedCpu} %";
        FixedGpuText.Text = $"{fans.FixedGpu} %";
        CpuCurve.SetPoints(fans.CpuCurve);
        GpuCurve.SetPoints(fans.GpuCurve);
    }

    private void CommitProfileUi(string name)
    {
        var cfg = _s.GetProfile(name);
        var light = cfg.Lighting;

        light.Enabled = LightEnabled.IsChecked == true;
        light.Mode = LightModes[Math.Max(0, LightMode.SelectedIndex)].Key;
        light.Brightness = (int)LightBrightness.Value;
        light.Speed = (int)LightSpeed.Value;
        light.Direction = Math.Max(0, LightDirection.SelectedIndex) + 1;
        light.Zones = Enumerable.Range(0, 4).Select(i => ToHex(_colors[i])).ToArray();
        light.EffectColor = ToHex(_colors[4]);
        light.Animation = SelectedAnimation?.Name ?? light.Animation;
        light.AnimationParams = ParseParams(AnimParams.Text);

        var fans = cfg.Fans;
        fans.Mode = FanTurbo.IsChecked == true ? "Turbo"
                  : FanFixed.IsChecked == true ? "Fixed"
                  : FanCurve.IsChecked == true ? "Curve"
                  : "Auto";
        fans.FixedCpu = (int)FixedCpu.Value;
        fans.FixedGpu = (int)FixedGpu.Value;
        fans.CpuCurve = CpuCurve.Points.Select(p => new CurvePoint(p.Temp, p.Percent)).ToList();
        fans.GpuCurve = GpuCurve.Points.Select(p => new CurvePoint(p.Temp, p.Percent)).ToList();
    }

    // ── Подсветка: интерфейс ─────────────────────────────────────────────────

    private bool IsStaticMode => LightMode.SelectedIndex <= 0;
    private bool IsAnimationMode => LightMode.SelectedIndex >= 0 && LightModes[LightMode.SelectedIndex].Key == "Animation";

    private void UpdateLightUi()
    {
        bool anim = IsAnimationMode;
        LightBody.IsEnabled = LightEnabled.IsChecked == true;
        EffectOptions.Visibility = IsStaticMode || anim ? Visibility.Collapsed : Visibility.Visible;
        AnimationOptions.Visibility = anim ? Visibility.Visible : Visibility.Collapsed;
        AllZonesButton.Visibility = IsStaticMode ? Visibility.Visible : Visibility.Collapsed;

        SwatchHint.Visibility = anim ? Visibility.Collapsed : Visibility.Visible;
        SwatchRow.Visibility = anim ? Visibility.Collapsed : Visibility.Visible;
        RgbGrid.Visibility = anim ? Visibility.Collapsed : Visibility.Visible;

        for (int i = 0; i < 4; i++)
            _swatches[i].Visibility = IsStaticMode ? Visibility.Visible : Visibility.Collapsed;
        _swatches[4].Visibility = IsStaticMode ? Visibility.Collapsed : Visibility.Visible;

        SwatchHint.Text = IsStaticMode
            ? "Выберите зону (слева направо) и задайте цвет:"
            : "Цвет эффекта:";

        int target = IsStaticMode ? (_selected < 4 ? _selected : 0) : 4;
        SelectSwatch(target);
    }

    private void SelectSwatch(int index)
    {
        _selected = index;
        for (int i = 0; i < 5; i++)
        {
            _swatches[i].BorderBrush = i == index ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x46));
            _swatches[i].BorderThickness = new Thickness(i == index ? 2.5 : 1);
        }
        RefreshSwatches();

        bool wasLoading = _loading;
        _loading = true;
        var c = _colors[index];
        SliderR.Value = c.R;
        SliderG.Value = c.G;
        SliderB.Value = c.B;
        HexBox.Text = ToHex(c);
        _loading = wasLoading;
    }

    private void RefreshSwatches()
    {
        for (int i = 0; i < 5; i++)
        {
            var c = _colors[i];
            _swatches[i].Background = new SolidColorBrush(c);
            double luminance = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            _swatches[i].Foreground = luminance > 140 ? Brushes.Black : Brushes.White;
        }
    }

    private void OnRgbChanged()
    {
        if (_loading)
            return;

        _colors[_selected] = Color.FromRgb((byte)SliderR.Value, (byte)SliderG.Value, (byte)SliderB.Value);
        RefreshSwatches();
        HexBox.Text = ToHex(_colors[_selected]);
    }

    private void OnHexEntered()
    {
        string text = HexBox.Text.Trim();
        if (!text.StartsWith('#'))
            text = "#" + text;
        if (text.Length != 7 || !text.Skip(1).All(Uri.IsHexDigit))
        {
            HexBox.Text = ToHex(_colors[_selected]);
            return;
        }

        _colors[_selected] = ParseColor(text);
        SelectSwatch(_selected);
    }

    // ── Вентиляторы: интерфейс ───────────────────────────────────────────────

    private void UpdateFanUi()
    {
        FixedPanel.Visibility = FanFixed.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CurvePanel.Visibility = FanCurve.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Общие / Виджет ───────────────────────────────────────────────────────

    private static int IndexOfProfile(string? name) => name is null ? 0 : Array.IndexOf(ProfileNames.All, name) + 1;
    private static string? ProfileAt(int index) => index <= 0 ? null : ProfileNames.All[index - 1];

    private void LoadGeneralUi()
    {
        AcProfileBox.SelectedIndex = IndexOfProfile(_s.AcProfile);
        DcProfileBox.SelectedIndex = IndexOfProfile(_s.DcProfile);
        ModeKeyBox.IsChecked = _s.ModeKeyEnabled;
        foreach (var pair in _cycleBoxes)
            pair.Value.IsChecked = _s.CycleProfiles.Contains(pair.Key);
        ToastBox.IsChecked = _s.ShowToast;
        StartupRevBox.IsChecked = _s.StartupRev;
        AllowTurboBox.IsChecked = _s.AllowTurbo;
        _autostartLoaded = Autostart.IsEnabled();
        AutostartBox.IsChecked = _autostartLoaded;
    }

    private void CommitGeneralUi()
    {
        _s.AcProfile = ProfileAt(AcProfileBox.SelectedIndex);
        _s.DcProfile = ProfileAt(DcProfileBox.SelectedIndex);
        _s.ModeKeyEnabled = ModeKeyBox.IsChecked == true;
        _s.CycleProfiles = ProfileNames.All.Where(n => _cycleBoxes[n].IsChecked == true).ToList();
        _s.ShowToast = ToastBox.IsChecked == true;
        _s.StartupRev = StartupRevBox.IsChecked == true;
        _s.AllowTurbo = AllowTurboBox.IsChecked == true;

        bool autostart = AutostartBox.IsChecked == true;
        if (autostart != _autostartLoaded)
        {
            Autostart.Set(autostart);
            _autostartLoaded = autostart;
        }
    }

    private void LoadWidgetUi()
    {
        var w = _s.Widget;
        WidgetEnabled.IsChecked = w.Enabled;
        WidgetLocked.IsChecked = w.Locked;
        WidgetScale.Value = w.Scale;
        WidgetScaleText.Text = $"{w.Scale:0.0}×";
        WShowMode.IsChecked = w.ShowMode;
        WShowCpu.IsChecked = w.ShowCpu;
        WShowGpu.IsChecked = w.ShowGpu;
        WShowRam.IsChecked = w.ShowRam;
        WShowVram.IsChecked = w.ShowVram;
        WShowFans.IsChecked = w.ShowFans;
        WShowBattery.IsChecked = w.ShowBattery;
        WGpuBattery.IsChecked = w.GpuStatsOnBattery;
    }

    private void CommitWidgetUi()
    {
        var w = _s.Widget;
        w.Enabled = WidgetEnabled.IsChecked == true;
        w.Locked = WidgetLocked.IsChecked == true;
        w.Scale = WidgetScale.Value;
        w.ShowMode = WShowMode.IsChecked == true;
        w.ShowCpu = WShowCpu.IsChecked == true;
        w.ShowGpu = WShowGpu.IsChecked == true;
        w.ShowRam = WShowRam.IsChecked == true;
        w.ShowVram = WShowVram.IsChecked == true;
        w.ShowFans = WShowFans.IsChecked == true;
        w.ShowBattery = WShowBattery.IsChecked == true;
        w.GpuStatsOnBattery = WGpuBattery.IsChecked == true;
    }

    /// <summary>Перенести значения с экрана в настройки (для текущей страницы).</summary>
    private void CommitPage()
    {
        if (IsProfilePage) CommitProfileUi(_page);
        else if (_page == "general") CommitGeneralUi();
        else if (_page == "widget") CommitWidgetUi();
    }

    // ── Действия ─────────────────────────────────────────────────────────────

    private async Task<bool> SaveAsync()
    {
        CommitPage();
        SaveStatus.Text = "Сохранение…";
        try
        {
            await _app.SaveSettingsAsync();

            bool turboVisible = NavList.Items.OfType<ListBoxItem>().Any(i => (string)i.Tag == "Turbo");
            if (turboVisible != _s.AllowTurbo)
            {
                _loading = true;
                RebuildNav();
                _loading = false;
                ShowPage();
            }

            SaveStatus.Text = "Сохранено ✓";
            return true;
        }
        catch (Exception ex)
        {
            SaveStatus.Text = "Ошибка: " + ex.Message;
            return false;
        }
    }

    private async Task ActivateAsync()
    {
        if (!IsProfilePage)
            return;

        string profile = _page;
        if (!await SaveAsync())
            return;

        try
        {
            await _app.Client.RequestAsync(IpcCommands.SetProfile, new SetProfileDto { Profile = profile });
            SaveStatus.Text = $"Включён режим: {ProfileNames.Title(profile)}";
        }
        catch (Exception ex)
        {
            SaveStatus.Text = "Ошибка: " + ex.Message;
        }
    }

    private async Task PreviewAsync()
    {
        if (!IsProfilePage)
            return;

        CommitProfileUi(_page);
        try
        {
            await _app.Client.RequestAsync(IpcCommands.PreviewLighting, _s.GetProfile(_page).Lighting);
            SaveStatus.Text = "Предпросмотр применён (не сохранён).";
        }
        catch (Exception ex)
        {
            SaveStatus.Text = "Ошибка: " + ex.Message;
        }
    }
}
