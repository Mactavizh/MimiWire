using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using QRCoder;
using Windows.Storage.Streams;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private const string ReleasesUrl = "https://github.com/Mactavizh/MimiWire/releases";
    private static readonly string[] GuideTitles = ["欢迎使用 MimiWire", "快速连接", "音频与进阶"];
    private Grid? onboarding;
    private Button? onboardingLink, guideSkip, guideBack, guideNext;
    private StackPanel? guideBody;
    private ScrollViewer? guideViewport;
    private Ellipse[] guideDots = [];
    private Image? guideQr;
    private int guidePage;

    private async Task ShowFirstRunOnboardingAsync()
    {
        if (App.AnySmoke || app.Settings.GetState().Settings.OnboardingCompleted) return;
        try
        {
            var peers = await session.ListPairedDevicesAsync();
            if (closing || app.Settings.GetState().Settings.OnboardingCompleted) return;
            if (peers.Count > 0)
                await app.Settings.SubmitAsync(new(OnboardingCompleted: true));
            else
                ShowOnboarding();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ShowOnboarding()
    {
        if (closing || onboarding is not null || modal is not null) return;
        CloseConnectionFlyouts();
        guideBody = new StackPanel { Spacing = 12, Margin = new Thickness(4, 4, 4, 8) };
        guideViewport = new ScrollViewer { Content = guideBody, HorizontalScrollMode = ScrollMode.Disabled };
        guideSkip = Button("跳过引导", () => _ = CompleteOnboardingAsync());
        guideBack = Button("上一步", () => SetGuidePage(guidePage - 1));
        guideNext = Primary("下一步", () =>
        {
            if (guidePage == GuideTitles.Length - 1) _ = CompleteOnboardingAsync();
            else SetGuidePage(guidePage + 1);
        });
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        guideDots = GuideTitles.Select(_ => new Ellipse { Width = 7, Height = 7 }).ToArray();
        foreach (var dot in guideDots) dots.Children.Add(dot);
        var footer = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new());
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new());
        Place(footer, guideSkip);
        Place(footer, dots, 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(guideBack);
        actions.Children.Add(guideNext);
        Place(footer, actions, 2);
        var layout = new Grid();
        layout.RowDefinitions.Add(new());
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Place(layout, guideViewport);
        Place(layout, footer, row: 1);
        var card = Card(layout, 20);
        card.MaxWidth = 640;
        card.MaxHeight = 520;
        card.Margin = new Thickness(20);
        onboarding = new Grid { Background = windowSurface, Children = { card } };
        Grid.SetRow(onboarding, 1);
        Nav.Visibility = Visibility.Collapsed;
        Root.Children.Add(onboarding);
        SetGuidePage(0);
        guideNext.Loaded += FocusGuide;
    }

    private void FocusGuide(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        button.Loaded -= FocusGuide;
        button.Focus(FocusState.Programmatic);
    }

    private void SetGuidePage(int index)
    {
        if (guideBody is null || index < 0 || index >= GuideTitles.Length) return;
        guidePage = index;
        guideBody.Children.Clear();
        guideQr = null;
        if (index == 0)
        {
            var inner = WithCorners(new Border
            {
                Width = 54, Height = 54, Background = accent, Child = new BrandGraphic(46, onAccent, solid: true)
            }, 12);
            var middle = WithCorners(new Border { Width = 64, Height = 64, Background = accentSoftPressed, Child = inner }, 14);
            guideBody.Children.Add(WithCorners(new Border
            {
                Width = 72, Height = 72, HorizontalAlignment = HorizontalAlignment.Left, Background = accentTint, Child = middle
            }, 16));
        }
        var heading = Label(GuideTitles[index], 26, true);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        guideBody.Children.Add(heading);
        switch (index)
        {
            case 0:
                GuideText("手机与电脑双向互传声音和麦克风，需两端配合使用");
                guideQr = new Image { Width = 112, Height = 112 };
                AutomationProperties.SetName(guideQr, "手机端下载二维码");
                var qrTile = new Border
                {
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                    CornerRadius = new CornerRadius(8), Child = guideQr
                };
                var download = new HyperlinkButton { Content = "打开下载页", NavigateUri = new Uri(ReleasesUrl), Foreground = accent };
                var downloadRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                downloadRow.Children.Add(qrTile);
                downloadRow.Children.Add(download);
                guideBody.Children.Add(downloadRow);
                _ = LoadGuideQrAsync(guideQr);
                break;
            case 1:
                GuideText("先在手机端开启监听，再在电脑端扫码或选择设备连接。");
                GuideCard("USB 有线", "用数据线连接手机和电脑。", "\uE88E");
                GuideCard("局域网", "手机与电脑接入同一个网络。", "\uE701");
                GuideCard("蓝牙", "先在两台设备的系统设置中完成蓝牙配对。", "\uE702");
                break;
            case 2:
                GuideCard("手机声音、手机麦克风 → 电脑", "在电脑上听手机声音，或使用手机麦克风。", "\uE8EA");
                GuideCard("电脑声音、电脑麦克风 → 手机", "在手机上听电脑声音，或监听电脑麦克风。", "\uE7F4");
                GuideText("使用手机麦克风时，可以在设置中一键安装虚拟声卡。关闭窗口可最小化到托盘，继续在后台低内存运行。");
                break;
        }
        StopMotion(guideBody);
        if (!reduceMotion && visible) PlayMotion(guideBody, null, Tween(guideBody, "Opacity", .5, 1, 180));
        guideBack!.Visibility = Show(index > 0);
        guideNext!.Content = index == GuideTitles.Length - 1 ? "开始使用" : "下一步";
        guideSkip!.IsEnabled = guideNext.IsEnabled = true;
        for (int i = 0; i < guideDots.Length; i++) guideDots[i].Fill = i == index ? accent : neutralTint;
        AutomationProperties.SetName(guideNext, $"{guideNext.Content}，第 {index + 1} 页，共 {GuideTitles.Length} 页");
        guideViewport!.ChangeView(null, 0, null, true);
    }

    private void GuideText(string text)
    {
        var label = Secondary(text, 14);
        label.TextWrapping = TextWrapping.Wrap;
        guideBody!.Children.Add(label);
    }

    private void GuideCard(string title, string description, string glyph) =>
        guideBody!.Children.Add(Card(SettingLabel(glyph, title, description), 10));

    private static async Task LoadGuideQrAsync(Image image)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(ReleasesUrl, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(png.GetGraphic(4));
        await writer.StoreAsync();
        writer.DetachStream();
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        image.Source = bitmap;
    }

    private async Task CompleteOnboardingAsync()
    {
        if (closing || guideSkip?.IsEnabled != true) return;
        guideSkip.IsEnabled = guideNext!.IsEnabled = guideBack!.IsEnabled = false;
        var result = await app.Settings.SubmitAsync(new(OnboardingCompleted: true));
        if (closing) return;
        CloseOnboarding();
        if (!result.Saved) ShowFeedback("暂时无法保存使用引导进度", InfoBarSeverity.Warning);
    }

    private void CloseOnboarding()
    {
        if (onboarding is null) return;
        StopMotion(guideBody!);
        guideNext!.Loaded -= FocusGuide;
        Root.Children.Remove(onboarding);
        Nav.Visibility = Visibility.Visible;
        onboarding = null;
        guideBody = null;
        guideViewport = null;
        guideQr = null;
        guideSkip = guideBack = guideNext = null;
        guideDots = [];
        if (!closing && page == "settings") onboardingLink?.Focus(FocusState.Programmatic);
    }

    private async Task<bool> CheckSmokeOnboardingAsync()
    {
        if (onboarding is not null || app.Settings.GetState().Settings.OnboardingCompleted) return false;
        Navigate("settings");
        Invoke(onboardingLink!);
        if (!await WaitForAsync(() => guideQr?.Source is BitmapImage { PixelWidth: > 0 } && onboarding?.IsLoaded == true)) return false;
        Invoke(guideNext!);
        if (!await WaitForAsync(() => guidePage == 1)) return false;
        Invoke(guideNext!);
        if (!await WaitForAsync(() => guidePage == 2 && (string)guideNext!.Content == "开始使用")) return false;
        Invoke(guideBack!);
        if (!await WaitForAsync(() => guidePage == 1)) return false;
        Invoke(guideSkip!);
        if (!await WaitForAsync(() => onboarding is null)) return false;
        bool completed = app.Settings.GetState().Settings.OnboardingCompleted && session.GetAudioSettings().OnboardingCompleted;
        Navigate("home");
        return completed && Nav.Visibility == Visibility.Visible;

        static void Invoke(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        static async Task<bool> WaitForAsync(Func<bool> condition)
        {
            for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
            return condition();
        }
    }
}
