using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using MimiWire.Core.Config;
using MimiWire.Core.Session;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private ToggleSwitch? decorationToggle;
    private Border? contrastRow;
    private readonly List<ComboBox> appearanceCombos = [];
    private BrandGraphic? aboutBrand;
    private Button? pairedToggle;
    private StackPanel? pairedList;
    private int pairedRefresh, easterTaps;
    private long lastEasterTap;

    private FrameworkElement BuildSettings()
    {
        var preferences = app.Settings.GetState().Settings;
        var body = new StackPanel { Spacing = 16 };
        body.Children.Add(Label("设置与关于", 28, true));

        var close = Combo(["最小化到托盘", "退出应用"], "关闭窗口时");
        close.SelectedIndex = app.TrayAvailable && preferences.CloseBehavior == CloseBehavior.MinimizeToTray ? 0 : 1;
        close.IsEnabled = app.TrayAvailable;
        close.SelectionChanged += (_, _) =>
        {
            if (!closing && close.SelectedIndex >= 0) _ = CommitAsync(new(CloseBehavior: close.SelectedIndex == 0 ? CloseBehavior.MinimizeToTray : CloseBehavior.Exit));
        };
        var startup = Switch("开机自动启动");
        startup.IsOn = StartupManager.IsEnabled();
        bool reverting = false;
        startup.Toggled += (_, _) =>
        {
            if (closing || reverting) return;
            try { StartupManager.SetEnabled(startup.IsOn); }
            catch (Exception)
            {
                reverting = true;
                startup.IsOn = StartupManager.IsEnabled();
                reverting = false;
                ShowFeedback("暂时无法更改开机启动设置", InfoBarSeverity.Warning);
            }
        };
        var device = Combo(["停止播放", "改用系统默认"], "输出设备断开时");
        device.SelectedIndex = (int)preferences.ExplicitOutputDisconnectBehavior;
        device.SelectionChanged += (_, _) =>
        {
            if (!closing && device.SelectedIndex >= 0) _ = CommitAsync(new(ExplicitOutputDisconnectBehavior: (ExplicitOutputDisconnectBehavior)device.SelectedIndex));
        };
        body.Children.Add(SettingsGroup("常规",
            SettingRow("\uE8BB", "关闭窗口时", close), SettingRow("\uE7E8", "开机自动启动（最小化到托盘）", startup),
            SettingRow("\uE7F5", "输出设备断开时", device, "仅适用于手机声音"), BuildVirtualCableRow()));

        var theme = AppearanceCombo(["跟随系统", "浅色", "深色"], "主题模式", (int)preferences.ThemeMode,
            index => new(ThemeMode: (ThemeMode)index));
        DarkContrastMode[] contrasts = [DarkContrastMode.Enhanced, DarkContrastMode.Default, DarkContrastMode.Soft];
        var contrast = AppearanceCombo(["增强（纯黑）", "默认", "柔和"], "深色模式对比度",
            Array.IndexOf(contrasts, preferences.DarkContrastMode), index => new(DarkContrastMode: contrasts[index]));
        contrastRow = SettingRow("\uE793", "深色模式对比度", contrast);
        contrastRow.Visibility = Show(Root.ActualTheme == ElementTheme.Dark);
        var backdrop = AppearanceCombo(["云母", "亚克力", "磨砂玻璃", "纯色"], "窗口背景", (int)preferences.WindowBackdropMode,
            index => new(WindowBackdropMode: (WindowBackdropMode)index));
        var accentOption = AppearanceCombo(["跟随系统", "鸢尾紫", "海湾蓝", "松石绿", "珊瑚橙"], "强调色", (int)preferences.AccentMode,
            index => new(AccentMode: (AccentMode)index));
        var motion = AppearanceCombo(["灵动", "标准", "关闭"], "界面动效", (int)preferences.MotionStyle,
            index => new(MotionStyle: (MotionStyle)index));
        var corners = AppearanceCombo(["方正", "默认", "圆润"], "卡片圆角", (int)preferences.CardCornerRadiusMode,
            index => new(CardCornerRadiusMode: (CardCornerRadiusMode)index));
        decorationToggle = Switch("状态装饰图形");
        decorationToggle.IsOn = preferences.ShowBrandDecoration;
        decorationToggle.IsEnabled = !highContrast;
        decorationToggle.Toggled += (_, _) =>
        {
            if (!closing) _ = CommitAsync(new(ShowBrandDecoration: decorationToggle.IsOn));
        };
        body.Children.Add(SettingsGroup("外观",
            SettingRow("\uE771", "主题模式", theme), contrastRow, SettingRow("\uE740", "窗口背景", backdrop),
            SettingRow("\uE790", "强调色", accentOption), SettingRow("\uE739", "卡片圆角", corners), SettingRow("\uE7C5", "界面动效", motion),
            SettingRow("\uE91B", "状态装饰图形", decorationToggle)));

        pairedList = new StackPanel { Spacing = 6 };
        var (devices, deviceViewport) = Disclosure("\uE8EA", "已配对设备", pairedList, expanded =>
        {
            if (expanded) _ = RefreshPairedDevicesAsync();
        });
        pairedToggle = devices;
        body.Children.Add(SettingsGroup("连接与配对",
            SettingLink("\uED14", "扫码配对", () => _ = ShowQrAsync()), devices, deviceViewport));
        onboardingLink = SettingLink("\uE82D", "使用引导", ShowOnboarding);
        body.Children.Add(onboardingLink);
        body.Children.Add(SettingLink("\uE946", "关于 MimiWire", () => Navigate("about")));
        return body;
    }

    private ComboBox AppearanceCombo(string[] items, string name, int selectedIndex, Func<int, AppSettingsPatch> patch)
    {
        var combo = Combo(items, name);
        combo.SelectedIndex = selectedIndex;
        combo.SelectionChanged += (_, _) =>
        {
            if (!closing && combo.SelectedIndex >= 0) _ = CommitAsync(patch(combo.SelectedIndex));
        };
        combo.DropDownClosed += (_, _) =>
        {
            if (appearanceWaitingForPopup) QueueAppearanceUpdate();
        };
        appearanceCombos.Add(combo);
        return combo;
    }

    private StackPanel SettingsGroup(string title, params FrameworkElement[] rows)
    {
        var body = new StackPanel { Spacing = 6 };
        var heading = Label(title, 14, true);
        heading.Margin = new Thickness(2, 0, 0, 3);
        body.Children.Add(heading);
        foreach (var row in rows) body.Children.Add(row);
        return body;
    }

    private Border SettingRow(string glyph, string name, FrameworkElement action, string? description = null)
    {
        if (action is ComboBox combo) combo.MinWidth = 142;
        return Card(Split(SettingLabel(glyph, name, description), action, 18), 12);
    }

    private Button SettingLink(string glyph, string name, Action click)
    {
        var link = Button(Split(SettingLabel(glyph, name, null), Glyph("\uE76C", 14), 18), click);
        link.HorizontalAlignment = HorizontalAlignment.Stretch;
        link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        link.Padding = new Thickness(12);
        StyleCardButton(link);
        AutomationProperties.SetName(link, name);
        return link;
    }

    private FrameworkElement SettingLabel(string glyph, string title, string? description)
    {
        var icon = Glyph(glyph);
        icon.Foreground = accent;
        var tile = WithCorners(new Border { Width = 38, Height = 38, Background = accentTint, Child = icon }, 12);
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Label(title));
        if (description is not null) text.Children.Add(Secondary(description));
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new());
        Place(row, tile);
        Place(row, text, 1);
        row.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    private async Task RefreshPairedDevicesAsync()
    {
        if (closing || pairedList is null) return;
        int version = ++pairedRefresh;
        try
        {
            var devices = await session.ListPairedDevicesAsync();
            if (closing || version != pairedRefresh) return;
            SetPairedDevices(devices);
        }
        catch (Exception)
        {
            if (!closing && version == pairedRefresh)
            {
                pairedList.Children.Clear();
                pairedList.Children.Add(Secondary("暂时无法读取已配对设备"));
            }
        }
    }

    private void SetPairedDevices(IReadOnlyList<PairedDevice> devices)
    {
        var list = pairedList!;
        list.Children.Clear();
        foreach (var device in devices)
        {
            string name = DeviceName(device.Name);
            string? last = device.LastConnectedAt is { } time ? $"{Channel(device.LastTransport)} · {time.ToLocalTime():yyyy-MM-dd HH:mm}" : null;
            list.Children.Add(SettingRow("\uE8EA", name, Button("撤销配对", () => _ = ConfirmRevokeAsync(device.Fingerprint, name)), last));
        }
        if (devices.Count == 0) list.Children.Add(Secondary("还没有已配对设备"));
    }

    private async Task ConfirmRevokeAsync(string fingerprint, string name)
    {
        await RunUiAsync(async () =>
        {
            var result = await ShowDialogAsync(new ContentDialog { Title = "撤销配对", Content = $"撤销与「{name}」的配对？",
                PrimaryButtonText = "撤销配对", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close });
            if (closing || result != ContentDialogResult.Primary) return;
            await session.RevokePairedDeviceAsync(fingerprint);
            if (!closing) await RefreshPairedDevicesAsync();
        }, "暂时无法撤销配对");
    }

    private TextBlock? aboutVersionText;

    private FrameworkElement BuildAbout()
    {
        var body = new StackPanel { Spacing = 16 };
        var back = new Button
        {
            Content = Glyph("\uE72B"),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            BorderThickness = new Thickness(0)
        };
        back.Click += (_, _) => Navigate("settings");
        AutomationProperties.SetName(back, "返回设置");
        body.Children.Add(Actions(back, Label("关于 MimiWire", 28, true)));
        var art = aboutBrand = new BrandGraphic(72, accent, solid: true);
        var badge = Button(art, () => { });
        badge.Background = Brush("SolidBackgroundFillColorBaseBrush");
        badge.BorderBrush = Brush("ControlStrokeColorDefaultBrush");
        badge.Resources["ButtonBackgroundPointerOver"] = badgeHover;
        badge.Resources["ButtonBackgroundPressed"] = badgePressed;
        badge.Resources["ButtonBorderBrushPointerOver"] = badgeStrokeHover;
        badge.Resources["ButtonBorderBrushPressed"] = badgeStrokePressed;
        badge.Width = badge.Height = 72;
        badge.Padding = new Thickness(0);
        WithCorners(badge, 18);
        AutomationProperties.SetName(badge, "MimiWire 标志");
        var toast = new InfoBar
        {
            Severity = InfoBarSeverity.Success, IsClosable = true, Title = "喵～耳朵竖起来了",
            Background = Brush("AboutEasterEggBackground"), Foreground = Brush("AboutEasterEggForeground")
        };
        badge.Click += (_, _) =>
        {
            if (app.AboutEasterEggShown) return;
            long now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(lastEasterTap, now).TotalSeconds > 1.5) easterTaps = 0;
            lastEasterTap = now;
            if (++easterTaps < 5) return;
            app.AboutEasterEggShown = true;
            if (PlayfulMotion) art.Celebrate(about: true);
            toast.IsOpen = true;
        };
        var version = typeof(App).Assembly.GetName().Version;
        var title = Label("MimiWire", 34, true);
        var slogan = Label("竖起耳朵，声音就到。");
        var versionText = aboutVersionText = Numeric(version is null ? "" : $"v{version.ToString(3)}", 13);
        foreach (var label in new[] { title, slogan, versionText }) label.Foreground = onAccent;
        slogan.Opacity = .8;
        versionText.Opacity = .74;
        var hero = new Grid { MinHeight = 236, Padding = new Thickness(22) };
        hero.Children.Add(badge);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        badge.VerticalAlignment = VerticalAlignment.Top;
        hero.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Spacing = 4, Children = { title, slogan, versionText } });
        body.Children.Add(WithCorners(new Border { Background = accent, Child = hero }, 8));
        body.Children.Add(toast);
        var source = new HyperlinkButton { Content = "源代码", NavigateUri = new Uri("https://github.com/Mactavizh/MimiWire") };
        body.Children.Add(source);
        return body;
    }

    private void OpenUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception) { ShowFeedback("暂时无法打开此链接", InfoBarSeverity.Warning); }
    }
}
