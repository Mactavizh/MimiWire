using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT;
using Path = System.IO.Path;

namespace MimiWire.App;

public sealed partial class MainWindow : Window
{
    private readonly App app;
    private readonly MimiWireClientSession session;
    private readonly DispatcherQueueTimer timer;
    private readonly DispatcherQueueTimer audioDrawingClock;
    private readonly AccessibilitySettings accessibility = new();
    private readonly UISettings systemUi = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SolidColorBrush accent = new(), accentTint = new(), onAccent = new();
    private readonly SolidColorBrush accentHover = new(), accentPressed = new(), accentOutline = new(),
        waveSecondary = new(), targetInk = new(), jitterInk = new(), chartGridInk = new(), neutralTint = new();
    private readonly SolidColorBrush windowSurface = new(), accentSoftHover = new(), accentSoftPressed = new();
    private readonly SolidColorBrush cardHover = new(), cardPressed = new(), cardStrokeHover = new(),
        badgeHover = new(), badgePressed = new(), badgeStrokeHover = new(), badgeStrokePressed = new();
    private readonly Dictionary<int, Border> cornerSources = [];
    private readonly GradientStop heroGlow = new() { Offset = 0 }, heroFade = new() { Offset = 1 };
    private readonly LinearGradientBrush heroGradient = new() { EndPoint = new Point(1, 1) };
    private readonly Dictionary<string, SolidColorBrush> themeBrushes = [];
    private readonly Dictionary<string, FrameworkElement> pages = [];
    private readonly InfoBar feedback = new() { IsClosable = true };
    private readonly TextBlock titleLinkLabel = Label("", 12);
    private readonly Ellipse titleLinkDot = new() { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel pageFrame = new() { Spacing = 12 };
    private XamlRoot? windowRoot;
    private bool closing, visible = true, highContrast, reduceMotion, activeWindow;
    private bool applyingAppearance, appearanceDirty, appearanceWaitingForPopup;
    private int appearanceQueued;
    private const int TitleStatusRadius = 14;
    private double cornerScale = 1;
    private double lastDpiScale;
    private string page = "home";
    private SessionSnapshot snapshot = new();
    private long lastChart;
    private MotionStyle effectiveMotion;
    private ContentDialog? modal;
    internal WindowMaterial? Material { get; private set; }

    internal bool IsUiLoaded => !closing && Root.IsLoaded;
    internal void ShowHome() => Navigate("home");
    private static string Logs => App.LogsDirectory;

    public MainWindow(App owner)
    {
        app = owner;
        session = owner.Session;
        InitializeComponent();
        InitializeNativeAccentResources();
        Root.Background = windowSurface;
        app.SetWindowIcon(this);
        ExtendsContentIntoTitleBar = true;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 740;
            presenter.PreferredMinimumHeight = 560;
        }
        TitleBrand.Content = new BrandGraphic(22, accent, compact: true);
        var status = new Grid { ColumnSpacing = 6 };
        status.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        status.ColumnDefinitions.Add(new());
        Place(status, titleLinkDot);
        Place(status, titleLinkLabel, 1);
        TitleStatus.Content = status;
        TitleStatus.Click += (_, _) => Navigate("home");
        AutomationProperties.SetName(TitleStatus, "连接状态，返回主页");
        heroGradient.GradientStops.Add(heroGlow);
        heroGradient.GradientStops.Add(heroFade);
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(160);
        timer.Tick += Tick;
        audioDrawingClock = DispatcherQueue.CreateTimer();
        audioDrawingClock.Interval = TimeSpan.FromMilliseconds(33);
        audioDrawingClock.Tick += AudioDrawingTick;
        Nav.SelectionChanged += NavChanged;
        Nav.ItemInvoked += NavInvoked;
        Scroller.SizeChanged += LayoutChanged;
        TitleBar.SizeChanged += TitleSizeChanged;
        TitleStatus.SizeChanged += TitleSizeChanged;
        Root.Loaded += Loaded;
        Root.ActualThemeChanged += ThemeChanged;
        systemUi.ColorValuesChanged += SystemColorsChanged;
        systemUi.AnimationsEnabledChanged += SystemAnimationsChanged;
        AppWindow.Closing += WindowClosing;
        AppWindow.Changed += WindowChanged;
        Activated += OnWindowActivated;
        Closed += WindowClosed;
        session.AudioDeviceInventoryChanged += InventoryChanged;
        ApplyAppearance();
        Navigate("home");
    }

    private async void Loaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= Loaded;
        windowRoot = Root.XamlRoot;
        windowRoot.Changed += XamlRootChanged;
        UpdateDragRegions();
        UpdateLayout();
        timer.Start();
        Poll();
        _ = ShowFirstRunOnboardingAsync();
        await RefreshAudioDevicesAsync();
        if (closing) return;
        if (!App.Smoke) { if (!App.SmokeTrayDestroy && !Live(snapshot) && !Waiting(snapshot)) _ = DiscoverAsync(); return; }
        App.SmokeStage = "appearance";
        bool appearancePassed = await CheckSmokeAppearanceAsync();
        string? appearanceFailure = appearancePassed ? null : App.SmokeStage;
        App.SmokeStage = "stress";
        var stress = await CheckSmokeAppearanceStressAsync();
        App.SmokeStage = "page layout";
        bool pagesLoaded = await CheckSmokePagesAsync();
        App.SmokeStage = "onboarding";
        bool onboardingPassed = await CheckSmokeOnboardingAsync();
        if (closing) return;
        bool passed = IsUiLoaded && endpointCount > 0 && !endpointError && pagesLoaded && appearancePassed && stress.Passed && onboardingPassed;
        App.WriteSmoke(new { passed, endpointCount, endpointError, uiLoaded = IsUiLoaded,
            pagesLoaded, appearancePassed, appearanceFailure, stress, onboardingPassed, trayShellAvailable = app.TrayAvailable, trayRegistered = app.TrayRegistered });
        Environment.ExitCode = passed ? 0 : 1;
        await app.ExitApplicationAsync();
    }

    private void WindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (app.Exiting || app.Destroying || (!App.SmokeTrayDestroy && app.TrayAvailable && app.MinimizeToTray))
            PrepareClose();
        else
        {
            args.Cancel = true;
            _ = app.ExitApplicationAsync();
        }
    }

    internal void DestroyToTray()
    {
        PrepareClose();
        Close();
    }

    private void WindowClosed(object sender, WindowEventArgs args)
    {
        PrepareClose();
        Closed -= WindowClosed;
        app.OnMainWindowClosed(this);
    }

    private void PrepareClose()
    {
        if (closing) return;
        closing = true;
        timer.Stop();
        timer.Tick -= Tick;
        StopWindowMotion();
        audioDrawingClock.Tick -= AudioDrawingTick;
        ClearCharts();
        CloseConnectionFlyouts();
        CancelQrDialog();
        CloseOnboarding();
        HideModal();
        lifetime.Cancel();
        lifetime.Dispose();
        if (windowRoot is not null) windowRoot.Changed -= XamlRootChanged;
        Root.Loaded -= Loaded;
        Root.ActualThemeChanged -= ThemeChanged;
        systemUi.ColorValuesChanged -= SystemColorsChanged;
        systemUi.AnimationsEnabledChanged -= SystemAnimationsChanged;
        Material?.Dispose();
        Material = null;
        Nav.SelectionChanged -= NavChanged;
        Nav.ItemInvoked -= NavInvoked;
        Scroller.SizeChanged -= LayoutChanged;
        TitleBar.SizeChanged -= TitleSizeChanged;
        TitleStatus.SizeChanged -= TitleSizeChanged;
        AppWindow.Closing -= WindowClosing;
        AppWindow.Changed -= WindowChanged;
        Activated -= OnWindowActivated;
        session.AudioDeviceInventoryChanged -= InventoryChanged;
        pageFrame.Children.Clear();
        pages.Clear();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (closing) return;
        activeWindow = args.WindowActivationState != WindowActivationState.Deactivated;
        Material?.SetInputActive(activeWindow);
        if (!activeWindow) aboutBrand?.StopMotion();
        if (visible && page == "home") UpdateHome(snapshot);
        if (page == "diagnostics") SyncDiagnosticDrawing(snapshot);
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (closing) return;
        bool nowVisible = sender.IsVisible && (sender.Presenter as OverlappedPresenter)?.State != OverlappedPresenterState.Minimized;
        if (visible != nowVisible)
        {
            visible = nowVisible;
            if (!visible)
            {
                timer.Stop();
                StopWindowMotion();
                ClearCharts();
                CloseConnectionFlyouts();
            }
            else if (Root.IsLoaded)
            {
                timer.Start();
                Poll();
            }
        }
        UpdateDragRegions();
    }

    private void TitleSizeChanged(object sender, SizeChangedEventArgs args) => UpdateDragRegions();
    private void XamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateDragRegions();
    private void LayoutChanged(object sender, SizeChangedEventArgs args) => UpdateLayout();

    private void UpdateDragRegions()
    {
        if (closing || windowRoot is null || TitleBar.ActualWidth <= 0) return;
        var bar = AppWindow.TitleBar;
        double scale = windowRoot.RasterizationScale;
        if (lastDpiScale != scale && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            lastDpiScale = scale;
            presenter.PreferredMinimumWidth = (int)Math.Ceiling(740 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Ceiling(560 * scale);
        }
        TitleItems.Margin = new Thickness(bar.LeftInset / scale + 16, 0, bar.RightInset / scale + 8, 0);
        var bounds = TitleStatus.TransformToVisual(Root).TransformBounds(new Rect(0, 0, TitleStatus.ActualWidth, TitleStatus.ActualHeight));
        int width = (int)Math.Round(TitleBar.ActualWidth * scale);
        int height = (int)Math.Round(TitleBar.ActualHeight * scale);
        int left = bar.LeftInset, right = Math.Max(left, width - bar.RightInset);
        int pillLeft = Math.Clamp((int)Math.Floor(bounds.Left * scale), left, right);
        int pillRight = Math.Clamp((int)Math.Ceiling(bounds.Right * scale), pillLeft, right);
        var rects = new List<RectInt32>(2);
        if (pillLeft > left) rects.Add(new(left, 0, pillLeft - left, height));
        if (right > pillRight) rects.Add(new(pillRight, 0, right - pillRight, height));
        bar.SetDragRectangles(rects.ToArray());
        if (pillRight > pillLeft)
        {
            int top = (int)Math.Floor(bounds.Top * scale);
            int bottom = (int)Math.Ceiling(bounds.Bottom * scale);
            InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough,
                [new RectInt32(pillLeft, top, pillRight - pillLeft, bottom - top)]);
        }
    }

    private void NavChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string target }) Navigate(target);
    }

    private void NavInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (page == "about" && args.InvokedItemContainer is NavigationViewItem { Tag: "settings" }) Navigate("settings");
    }

    private void Navigate(string target)
    {
        if (closing || (pageFrame.Children.Count > 0 && page == target)) return;
        string previousPage = page;
        StopWindowMotion();
        if (page == "home")
        {
            CloseConnectionFlyouts();
        }
        if (page == "diagnostics") ClearCharts();
        page = target;
        if (appearanceWaitingForPopup) QueueAppearanceUpdate();
        var nav = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>()
            .FirstOrDefault(item => (string)item.Tag == (target == "about" ? "settings" : target));
        if (!pages.TryGetValue(target, out var content))
            pages[target] = content = target switch
            {
                "home" => BuildHome(), "presets" => BuildPresets(), "diagnostics" => BuildDiagnostics(),
                "settings" => BuildSettings(), _ => BuildAbout()
            };
        pageFrame.Children.Clear();
        pageFrame.Children.Add(content);
        PageHost.Children.Clear();
        SettingsPageHost.Children.Clear();
        bool settingsPage = target is "settings" or "about";
        PageHost.Visibility = Show(!settingsPage);
        SettingsPageHost.Visibility = Show(settingsPage);
        (settingsPage ? SettingsPageHost : PageHost).Children.Add(pageFrame);
        feedback.IsOpen = false;
        pageFrame.Children.Add(feedback);
        if (!ReferenceEquals(Nav.SelectedItem, nav)) Nav.SelectedItem = nav;
        Scroller.ChangeView(null, 0, null, true);
        UpdateLayout();
        AnimatePage(previousPage);
        if (target == "home" && Root.IsLoaded)
        {
            _ = RefreshAudioDevicesAsync();
            if (!App.Smoke && !App.SmokeTrayDestroy && targets.Count == 0) _ = DiscoverAsync();
        }
        if (target == "presets") SyncPresetSelection();
        if (target == "settings") _ = RefreshPairedDevicesAsync();
        if (target == "settings") _ = RefreshVirtualCableRowAsync();
        if (Root.IsLoaded) Poll();
    }

    private void UpdateLayout()
    {
        double width = Scroller.ActualWidth;
        double margin = width < 900 ? 20 : 36;
        PageHost.Padding = new Thickness(margin, 24, margin, 28);
        SettingsPageHost.Padding = PageHost.Padding;
        LayoutHome(width);
        LayoutPresets(width);
        LayoutDiagnostics(width);
    }

    private void Tick(DispatcherQueueTimer sender, object args)
    {
        if (closing || !visible) return;
        long now = Stopwatch.GetTimestamp();
        if (highContrast != accessibility.HighContrast) QueueAppearanceUpdate();
        Poll();
        if (page == "diagnostics" && Stopwatch.GetElapsedTime(lastChart, now).TotalMilliseconds >= 475)
        {
            UpdateDiagnostics(snapshot);
            lastChart = now;
        }
    }

    private void Poll()
    {
        if (closing || !visible) return;
        long now = Stopwatch.GetTimestamp();
        var previousDevice = snapshot.ConnectedDevice;
        snapshot = ReadWindowSnapshot();
        if (page == "settings" && snapshot.ConnectedDevice is { } device && device != previousDevice)
            _ = RefreshPairedDevicesAsync();
        string label = LinkLabel(snapshot.LinkState);
        string summary = Live(snapshot) ? $"{ConnectedPhoneName(snapshot)} · {Channel(snapshot.TransportKind)}" : label;
        if (titleLinkLabel.Text != summary)
        {
            titleLinkLabel.Text = summary;
            ToolTipService.SetToolTip(TitleStatus, Live(snapshot) ? $"{label} · {summary}" : label);
        }
        titleLinkDot.Fill = snapshot.LinkState == LinkState.Degraded ? Brush("SystemFillColorCautionBrush") :
            Live(snapshot) ? accent : Brush("TextFillColorSecondaryBrush");
        if (page == "home")
        {
            UpdateHome(snapshot);
            UpdateAudioDrawing(snapshot, now);
        }
        if (page == "presets") UpdatePresetStatus(snapshot);
        if (page == "diagnostics") SyncDiagnosticDrawing(snapshot);
        UpdateSas(snapshot);
    }

    private void ThemeChanged(FrameworkElement sender, object args) => QueueAppearanceUpdate();
    private void SystemColorsChanged(UISettings sender, object args) => QueueAppearanceUpdate();
    private void SystemAnimationsChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args) => QueueAppearanceUpdate();
    private void QueueAppearanceUpdate()
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            if (closing) return;
            if (applyingAppearance)
            {
                appearanceDirty = true;
                return;
            }
        }
        if (Interlocked.Exchange(ref appearanceQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Interlocked.Exchange(ref appearanceQueued, 0);
            ApplyAppearance();
        }))
            Interlocked.Exchange(ref appearanceQueued, 0);
    }

    private void ApplyAppearance()
    {
        if (closing) return;
        if (applyingAppearance)
        {
            appearanceDirty = true;
            return;
        }
        // SelectionChanged can run while WinUI still owns an open popup.
        appearanceWaitingForPopup = page == "settings" && appearanceCombos.Any(combo => combo.IsLoaded && combo.IsDropDownOpen);
        if (appearanceWaitingForPopup) return;
        applyingAppearance = true;
        try { ApplyAppearance(app.Settings.GetState().Settings); }
        finally
        {
            applyingAppearance = false;
            if (appearanceDirty)
            {
                appearanceDirty = false;
                QueueAppearanceUpdate();
            }
        }
    }

    private void ApplyAppearance(AudioSettings settings)
    {
        highContrast = accessibility.HighContrast;
        var motion = systemUi.AnimationsEnabled ? settings.MotionStyle : MotionStyle.Off;
        if (effectiveMotion != motion)
        {
            StopWindowMotion();
            audioDrawingClock.Interval = TimeSpan.FromMilliseconds(motion == MotionStyle.Off ? 500 : 33);
        }
        effectiveMotion = motion;
        reduceMotion = motion == MotionStyle.Off;
        var backdropMode = highContrast ? WindowBackdropMode.Solid : settings.WindowBackdropMode;
        // A departing controller must not receive another theme notification.
        if (Material is { } oldMaterial && oldMaterial.Mode != backdropMode)
        {
            Material = null;
            oldMaterial.Dispose();
        }
        var requestedTheme = highContrast ? ElementTheme.Default : settings.ThemeMode switch
        {
            ThemeMode.Light => ElementTheme.Light, ThemeMode.Dark => ElementTheme.Dark, _ => ElementTheme.Default
        };
        if (Root.RequestedTheme != requestedTheme) Root.RequestedTheme = requestedTheme;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        if (contrastRow is not null) contrastRow.Visibility = Show(dark);
        CopyBrush("CardBackgroundFillColorDefaultBrush", CardColors.Background);
        CopyBrush("CardStrokeColorDefaultBrush", CardColors.BorderBrush);
        CopyBrush("ControlStrokeColorDefaultBrush", ControlColors.BorderBrush);
        CopyBrush("SolidBackgroundFillColorBaseBrush", ControlColors.Background);
        CopyBrush("SystemFillColorCautionBrush", StatusColors.Background);
        CopyBrush("SystemFillColorCriticalBrush", StatusColors.BorderBrush);
        CopyBrush("TextFillColorPrimaryBrush", PrimaryColor.Foreground);
        CopyBrush("TextFillColorSecondaryBrush", SecondaryColor.Foreground);
        var baseColor = ((SolidColorBrush)Brush("SolidBackgroundFillColorBaseBrush")).Color;
        if (dark && !highContrast)
        {
            (uint surface, uint card, uint stroke) = settings.DarkContrastMode switch
            {
                DarkContrastMode.Enhanced => (0x08080Au, 0x111216u, 0x454852u),
                DarkContrastMode.Soft => (0x22252Eu, 0x2C303Bu, 0x404552u),
                _ => (0x16181Eu, 0x1F222Bu, 0x373B47u)
            };
            baseColor = Rgb(surface);
            SetBrush("SolidBackgroundFillColorBaseBrush", baseColor);
            SetBrush("CardBackgroundFillColorDefaultBrush", Rgb(card));
            SetBrush("CardStrokeColorDefaultBrush", Rgb(stroke));
        }
        ApplyBackdrop(backdropMode, settings.DarkContrastMode, baseColor, dark);
        ApplyTitleBar(dark);
        ApplyCornerRadius(settings.CardCornerRadiusMode);
        var color = highContrast ? systemUi.UIElementColor(UIElementType.Highlight) : settings.AccentMode switch
        {
            AccentMode.Iris => Rgb(dark ? 0xC8BFFFu : 0x5D4BD6u),
            AccentMode.Bay => Rgb(dark ? 0xA6C8FFu : 0x2568B8u),
            AccentMode.Teal => Rgb(dark ? 0x82DBC8u : 0x136C5Du),
            AccentMode.Coral => Rgb(dark ? 0xFFB49Bu : 0xAC4526u),
            _ => systemUi.GetColorValue(dark ? UIColorType.AccentLight2 : UIColorType.AccentDark2)
        };
        var foreground = ((SolidColorBrush)Brush("TextFillColorPrimaryBrush")).Color;
        SetBrush("AboutEasterEggBackground", highContrast ? baseColor : Rgb(dark ? 0x153329u : 0xE6F5EAu));
        SetBrush("AboutEasterEggForeground", highContrast ? foreground : Rgb(dark ? 0xF5FFF9u : 0x163B2Bu));
        UpdateCardInteractionColors(baseColor, foreground);
        bool tealAccent = color.G > color.R + 12 && color.B < color.G + 55;
        var secondary = highContrast ? foreground : tealAccent
            ? dark ? Color.FromArgb(255, 187, 163, 255) : Color.FromArgb(255, 107, 77, 179)
            : dark ? Color.FromArgb(255, 117, 220, 205) : Color.FromArgb(255, 24, 114, 109);
        accent.Color = color;
        if (!Root.Resources.TryGetValue("SystemAccentColor", out var oldAccent) || oldAccent is not Color previous || previous != color)
            Root.Resources["SystemAccentColor"] = color;
        accentTint.Color = WithAlpha(color, highContrast ? (byte)0 : (byte)41);
        accentSoftHover.Color = WithAlpha(color, highContrast ? (byte)0 : (byte)55);
        accentSoftPressed.Color = WithAlpha(color, highContrast ? (byte)0 : (byte)68);
        accentOutline.Color = WithAlpha(color, highContrast ? (byte)255 : (byte)96);
        onAccent.Color = highContrast ? systemUi.UIElementColor(UIElementType.HighlightText)
            : Luminance(color) >= .179 ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        var interactionTone = onAccent.Color == Microsoft.UI.Colors.Black ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        accentHover.Color = highContrast ? color : Blend(color, interactionTone, .10);
        accentPressed.Color = highContrast ? color : Blend(color, interactionTone, .18);
        heroGlow.Color = WithAlpha(color, 48);
        heroFade.Color = WithAlpha(color, 9);
        targetInk.Color = highContrast ? foreground : dark ? Color.FromArgb(255, 173, 184, 207) : Color.FromArgb(255, 98, 110, 139);
        jitterInk.Color = secondary;
        waveSecondary.Color = WithAlpha(secondary, highContrast ? (byte)255 : (byte)140);
        chartGridInk.Color = WithAlpha(foreground, highContrast ? (byte)170 : dark ? (byte)58 : (byte)43);
        neutralTint.Color = WithAlpha(foreground, highContrast ? (byte)0 : dark ? (byte)19 : (byte)13);
        if (decorationToggle is not null) decorationToggle.IsEnabled = !highContrast;
        if (segments[0] is not null) UpdateSegments();
        UpdatePresetCardColors();
        if (homeBrand is not null && page == "home") UpdateHome(snapshot);
        SyncDiagnosticDrawing(snapshot);
    }

    private void ApplyTitleBar(bool dark)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = AppWindow.TitleBar;
        var foreground = highContrast ? systemUi.UIElementColor(UIElementType.WindowText) : Rgb(dark ? 0xF4F4F6u : 0x1B1B1Fu);
        var highlight = highContrast ? systemUi.UIElementColor(UIElementType.Highlight) : WithAlpha(foreground, 25);
        bar.ButtonBackgroundColor = highContrast ? systemUi.UIElementColor(UIElementType.Window) : Microsoft.UI.Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = bar.ButtonBackgroundColor;
        bar.ButtonForegroundColor = foreground;
        bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor =
            highContrast ? systemUi.UIElementColor(UIElementType.HighlightText) : foreground;
        bar.ButtonHoverBackgroundColor = highlight;
        bar.ButtonPressedBackgroundColor = highContrast ? highlight : WithAlpha(foreground, 44);
        bar.ButtonInactiveForegroundColor = highContrast
            ? systemUi.UIElementColor(UIElementType.GrayText) : Rgb(dark ? 0xAEAFB8u : 0x65656Cu);
    }

    private void UpdateCardInteractionColors(Color surface, Color foreground)
    {
        var fill = ((SolidColorBrush)Brush("CardBackgroundFillColorDefaultBrush")).Color;
        var stroke = ((SolidColorBrush)Brush("CardStrokeColorDefaultBrush")).Color;
        var badgeStroke = ((SolidColorBrush)Brush("ControlStrokeColorDefaultBrush")).Color;
        var highlight = highContrast ? systemUi.UIElementColor(UIElementType.Highlight) : foreground;
        cardHover.Color = Tint(fill, .05);
        cardPressed.Color = Tint(fill, .09);
        cardStrokeHover.Color = highContrast ? highlight : Tint(stroke, .10);
        badgeHover.Color = Tint(surface, .05);
        badgePressed.Color = Tint(surface, .09);
        badgeStrokeHover.Color = highContrast ? highlight : Tint(badgeStroke, .09);
        badgeStrokePressed.Color = highContrast ? highlight : Tint(badgeStroke, .17);

        Color Tint(Color color, double ratio) => highContrast ? color : WithAlpha(Blend(color, foreground, ratio), color.A);
    }

    private void SetBrush(string key, Color color)
    {
        var brush = (SolidColorBrush)Brush(key);
        brush.Color = color;
        brush.Opacity = 1;
    }

    private void ApplyBackdrop(WindowBackdropMode mode, DarkContrastMode contrast, Color surface, bool dark)
    {
        if (Material is not null) Material.SetAppearance(dark, contrast, surface);
        else if (WindowMaterial.IsSupported(mode))
        {
            var material = Material = new WindowMaterial(mode);
            material.SetAppearance(dark, contrast, surface);
            material.SetInputActive(activeWindow);
            material.Attach(() => this.As<ICompositionSupportsSystemBackdrop>(), App.SmokeBackdropFailure == mode);
        }
        windowSurface.Color = Material?.IsAttached == true ? WithAlpha(surface, dark ? (byte)56 : (byte)20) : surface;
    }

    private static Color Rgb(uint hex) => Color.FromArgb(255, (byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Blend(Color from, Color to, double ratio)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * ratio);
        return Color.FromArgb(255, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            double value = channel / 255d;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }

    internal bool HasBackdrop(WindowBackdropMode mode) => Material is { IsAttached: true } && Material.Mode == mode;
    internal bool HasOpaqueBackdropFallback(WindowBackdropMode mode) =>
        Material is { AttachmentFailed: true, FailedControllerDisposed: true } && Material.Mode == mode &&
        !Material.IsAttached && windowSurface.Color.A == 255;

    internal async Task<bool> SetSmokeAppearanceAsync(AppSettingsPatch patch)
    {
        var result = await app.Settings.SubmitAsync(patch);
        if (closing) return false;
        QueueAppearanceUpdate();
        await Task.Delay(60);
        return !closing && result.Saved && result.AppliedLocally;
    }

    private async Task<bool> CheckSmokeAppearanceAsync()
    {
        Navigate("settings");
        if (!await SetSmokeAppearanceAsync(new(ThemeMode: ThemeMode.Dark, WindowBackdropMode: WindowBackdropMode.Solid)))
            return false;
        if (!await CheckSmokeNativeAccentAsync()) return false;
        foreach (var (mode, background, card) in new[]
        {
            (DarkContrastMode.Enhanced, 0x08080Au, 0x111216u),
            (DarkContrastMode.Default, 0x16181Eu, 0x1F222Bu),
            (DarkContrastMode.Soft, 0x22252Eu, 0x2C303Bu)
        })
        {
            App.SmokeStage = $"contrast {mode}";
            if (!await SetSmokeAppearanceAsync(new(DarkContrastMode: mode)) || contrastRow?.Visibility != Visibility.Visible ||
                Material is not null || windowSurface.Color != Rgb(background) ||
                ((SolidColorBrush)contrastRow.Background).Color != Rgb(card)) return false;
        }
        foreach (var (mode, radius) in new[] { (CardCornerRadiusMode.Sharp, 4), (CardCornerRadiusMode.Rounded, 14), (CardCornerRadiusMode.Default, 8) })
        {
            App.SmokeStage = $"corners {mode}";
            if (!await SetSmokeAppearanceAsync(new(CardCornerRadiusMode: mode)) ||
                contrastRow?.CornerRadius.TopLeft != radius || pairedToggle?.CornerRadius.TopLeft != radius ||
                TitleStatus.CornerRadius.TopLeft != (mode == CardCornerRadiusMode.Sharp ? 7 : 14) ||
                channelPill.CornerRadius.TopLeft != (mode == CardCornerRadiusMode.Sharp ? 4 : 6) ||
                heroTint.CornerRadius.TopLeft != radius || mix.Any(card => card.Card.CornerRadius.TopLeft != radius) ||
                !ReferenceEquals(contrastRow.Background, pairedToggle.Background) ||
                !ReferenceEquals(contrastRow.BorderBrush, pairedToggle.BorderBrush)) return false;
        }
        foreach (var (mode, motion) in new[]
        {
            (WindowBackdropMode.Mica, MotionStyle.Off),
            (WindowBackdropMode.Acrylic, MotionStyle.Standard),
            (WindowBackdropMode.FrostedGlass, MotionStyle.Playful)
        })
        {
            App.SmokeStage = $"backdrop {mode}";
            if (!await SetSmokeAppearanceAsync(new(WindowBackdropMode: mode, MotionStyle: motion))) return false;
            bool attached = WindowMaterial.IsSupported(mode) ? HasBackdrop(mode) : Material is null;
            if (!attached || effectiveMotion != (systemUi.AnimationsEnabled ? motion : MotionStyle.Off)) return false;
            Navigate("about");
            Navigate("settings");
        }
        var frosted = Material;
        App.SmokeStage = "appearance light solid";
        if (!await SetSmokeAppearanceAsync(new(ThemeMode: ThemeMode.Light, WindowBackdropMode: WindowBackdropMode.Solid))) return false;
        return contrastRow?.Visibility == Visibility.Collapsed && frosted?.IsAttached != true &&
            Material is null && windowSurface.Color.A == 255 && !audioDrawingClock.IsRunning;
    }

    private async Task<bool> CheckSmokePagesAsync()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter || windowRoot is null) return false;
        double scale = windowRoot.RasterizationScale;
        AppWindow.Resize(new SizeInt32((int)Math.Ceiling(780 * scale), (int)Math.Ceiling(720 * scale)));
        await Task.Delay(100);
        foreach (string target in new[] { "presets", "diagnostics", "settings", "about", "home" })
        {
            Navigate(target);
            if (target == "settings")
            {
                if (!await CheckSmokeDisclosureAsync()) return false;
                pairedRefresh++;
                SetPairedDevices([new("smoke-phone", "SAMPLE-A", DateTimeOffset.UnixEpoch, TransportKind.LanUdp)]);
            }
            presenter.Maximize();
            await Task.Delay(100);
            if (closing || presenter.State != OverlappedPresenterState.Maximized) return false;
            double maximizedWidth = Scroller.ActualWidth;
            presenter.Restore();
            await Task.Delay(100);
            if (closing || presenter.State != OverlappedPresenterState.Restored || Scroller.ActualWidth >= maximizedWidth ||
                Scroller.ActualWidth >= 840 || !pages[target].IsLoaded || !FitsViewport(pages[target]) || Scroller.ScrollableWidth > 1)
                return false;
            bool fits = target switch
            {
                "home" => mix.All(card => FitsViewport(card.Card) && card.Icon.Width == 36) &&
                    FitsViewport(idleControls) && FitsViewport(connectButton) && CheckSelectedChannelStyle() &&
                    mix.Take(2).All(card => card.Slider is { IsThumbToolTipEnabled: false }) &&
                    (homeBrand!.Visibility == Visibility.Collapsed || FitsViewport(homeBrand)),
                "presets" => presetButtons.All(FitsViewport) && detailCards.All(FitsViewport) && FitsViewport(customSwitch),
                "diagnostics" => kpiCards.All(FitsViewport) && chartCards.All(FitsViewport) &&
                    FitsViewport(diagnosticsExport!) && CheckSmokeChartsClearOnDisconnect(),
                "settings" => pairedList!.Children[0] is FrameworkElement first && first.ActualHeight >= 62 &&
                    first.TransformToVisual(pairedList).TransformPoint(new Point()).Y >= 0 &&
                    FitsViewport(pairedToggle!) && FitsViewport(first) && DeviceName("SAMPLE-A") == "SAMPLE-A",
                "about" => aboutVersionText is { Text: "v2.0.0" },
                _ => true
            };
            if (!fits) return false;
        }
        LayoutHome(1100);
        bool wideMatrix = Grid.GetColumn(mix[1].Card) == 1 && Grid.GetRow(mix[2].Card) == 3;
        LayoutHome(800);
        bool narrowMatrix = mix.All(card => Grid.GetColumn(card.Card) == 0) && Grid.GetRow(mix[3].Card) == 4;
        UpdateLayout();
        return hero is { ActualHeight: 168 } && bars.GetLength(1) == 48 && wideMatrix && narrowMatrix &&
               presetButtons.Length == 5 && resilienceSegments.Length == 5 && detailCards.Length == 2 &&
               diagnosticValues.Length == 5 && chartCards.Length == 2;

        bool FitsViewport(FrameworkElement element)
        {
            var bounds = element.TransformToVisual(Scroller).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return element.ActualWidth > 0 && bounds.X >= -1 && bounds.Right <= Scroller.ActualWidth + 1;
        }
    }

    private async Task<bool> CheckSmokeDisclosureAsync()
    {
        var list = pairedList!;
        var viewport = (FrameworkElement)list.Parent;
        var invoke = (IInvokeProvider)new ButtonAutomationPeer(pairedToggle!).GetPattern(PatternInterface.Invoke);
        bool sawReveal = false;
        viewport.SizeChanged += CheckReveal;
        try
        {
            invoke.Invoke();
            await Task.Delay(275);
            return viewport.Visibility == Visibility.Visible && viewport.Clip is null &&
                double.IsNaN(viewport.Height) && (reduceMotion || sawReveal);
        }
        finally { viewport.SizeChanged -= CheckReveal; }

        void CheckReveal(object sender, SizeChangedEventArgs args) =>
            sawReveal |= viewport.Clip is RectangleGeometry && args.NewSize.Height > 0 &&
                args.NewSize.Height < list.ActualHeight;
    }

    private async Task CommitAsync(AppSettingsPatch patch, bool debounce = false)
    {
        var state = app.Settings.GetState();
        var pending = app.Settings.SubmitAsync(patch, state.Revision, debounce);
        if (patch.ChangesAppearance)
            QueueAppearanceUpdate();
        var result = await pending;
        if (closing || result.Submission == AppSettingsSubmission.StaleRevision) return;
        if (result.Submission == AppSettingsSubmission.Accepted && result.Revision < app.Settings.GetState().Revision) return;
        if (patch.ChangesAppearance && !result.Saved) QueueAppearanceUpdate();
        if (!result.Saved || !result.AppliedLocally)
            ShowFeedback(!result.Saved ? "设置未保存，请检查输入" : "设置已保存，暂未应用到本机", InfoBarSeverity.Warning);
    }

    private void ShowFeedback(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        if (closing) return;
        feedback.Title = message;
        feedback.Severity = severity;
        feedback.IsOpen = true;
        feedback.StartBringIntoView();
    }

    private async Task RunUiAsync(Func<Task> action, string failure)
    {
        if (closing) return;
        try { await action(); }
        catch (Exception) when (closing) { }
        catch (Exception) { ShowFeedback(failure, InfoBarSeverity.Warning); }
    }

    private void HideModal()
    {
        try { modal?.Hide(); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (closing || modal is not null || Root.XamlRoot is null) return ContentDialogResult.None;
        WithNativeAccent(dialog, "AccentButton");
        dialog.XamlRoot = Root.XamlRoot;
        modal = dialog;
        try { return await dialog.ShowAsync(); }
        finally { if (ReferenceEquals(modal, dialog)) modal = null; }
    }

    private Brush Brush(string key)
    {
        if (!themeBrushes.TryGetValue(key, out var brush)) themeBrushes[key] = brush = new();
        return brush;
    }
    private void CopyBrush(string key, Brush source)
    {
        if (source is SolidColorBrush color && Brush(key) is SolidColorBrush destination)
        {
            if (destination.Color != color.Color) destination.Color = color.Color;
            if (destination.Opacity != color.Opacity) destination.Opacity = color.Opacity;
        }
    }
    private static TextBlock Label(string text, double size = 14, bool strong = false) => new()
    {
        Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
        FontWeight = strong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private TextBlock Secondary(string text, double size = 12)
    {
        var label = Label(text, size);
        label.Foreground = Brush("TextFillColorSecondaryBrush");
        return label;
    }
    private static TextBlock Numeric(string text, double size = 14, bool strong = false)
    {
        var label = Label(text, size, strong);
        Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        return label;
    }
    private static FontIcon Glyph(string code, double size = 16) => new() { Glyph = code, FontSize = size };
    private static Grid Columns(int columns, double gap = 0)
    {
        var grid = new Grid { ColumnSpacing = gap };
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
        return grid;
    }
    private static void Place(Grid grid, FrameworkElement item, int column = 0, int row = 0)
    {
        Grid.SetColumn(item, column);
        Grid.SetRow(item, row);
        grid.Children.Add(item);
    }
    private static Grid Split(FrameworkElement left, FrameworkElement right, double gap = 8)
    {
        var grid = new Grid { ColumnSpacing = gap };
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Place(grid, left);
        Place(grid, right, 1);
        return grid;
    }
    private Border Card(UIElement child, double padding = 16) => WithCorners(new Border
    {
        Style = (Style)Application.Current.Resources["CardBorderStyle"], Child = child, Padding = new Thickness(padding),
        Background = Brush("CardBackgroundFillColorDefaultBrush"), BorderBrush = Brush("CardStrokeColorDefaultBrush")
    }, 8);

    private void StyleCardButton(Button button)
    {
        WithCorners(button, 8);
        button.Background = Brush("CardBackgroundFillColorDefaultBrush");
        button.BorderBrush = Brush("CardStrokeColorDefaultBrush");
        button.BorderThickness = new Thickness(1);
        button.Resources["ButtonBackgroundPointerOver"] = cardHover;
        button.Resources["ButtonBackgroundPressed"] = cardPressed;
        button.Resources["ButtonBorderBrushPointerOver"] = cardStrokeHover;
        button.Resources["ButtonBorderBrushPressed"] = cardStrokeHover;
    }

    private T WithCorners<T>(T element, int defaultRadius) where T : FrameworkElement
    {
        if (!cornerSources.TryGetValue(defaultRadius, out var source))
            cornerSources[defaultRadius] = source = new Border { CornerRadius = CornerRadiusFor(defaultRadius) };
        element.SetBinding(element is Border ? Border.CornerRadiusProperty : Control.CornerRadiusProperty,
            new Binding { Source = source, Path = new PropertyPath(nameof(Border.CornerRadius)), Mode = BindingMode.OneWay });
        return element;
    }

    private CornerRadius CornerRadiusFor(int defaultRadius) => new(Math.Round(defaultRadius * cornerScale));
    private CornerRadius ChannelPillCorners => new(Math.Min(6, CornerRadiusFor(8).TopLeft));

    private void ApplyCornerRadius(CardCornerRadiusMode mode)
    {
        double scale = mode switch { CardCornerRadiusMode.Sharp => .5, CardCornerRadiusMode.Rounded => 1.75, _ => 1 };
        if (cornerScale == scale) return;
        cornerScale = scale;
        TitleStatus.CornerRadius = new CornerRadius(TitleStatusRadius * Math.Min(1, scale));
        if (channelPill is not null) channelPill.CornerRadius = ChannelPillCorners;
        foreach (var (radius, source) in cornerSources) source.CornerRadius = CornerRadiusFor(radius);
    }

    private Button Button(object content, Action action)
    {
        var button = WithCorners(new Button { Content = content }, 4);
        button.Click += (_, _) => action();
        return button;
    }
    private Button Primary(string content, Action action)
    {
        var button = Button(content, action);
        button.Background = accent;
        button.Foreground = onAccent;
        button.Resources["ButtonBackgroundPointerOver"] = accentHover;
        button.Resources["ButtonBackgroundPressed"] = accentPressed;
        button.Resources["ButtonForegroundPointerOver"] = onAccent;
        button.Resources["ButtonForegroundPressed"] = onAccent;
        return button;
    }
    private ToggleSwitch Switch(string name)
    {
        var control = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(control, name);
        return WithNativeAccent(control, "ToggleSwitch");
    }
    private ComboBox Combo(IEnumerable<string> items, string name)
    {
        var combo = WithCorners(new ComboBox { ItemsSource = items, HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0, VerticalAlignment = VerticalAlignment.Center }, 4);
        AutomationProperties.SetName(combo, name);
        return WithNativeAccent(combo, "ComboBox");
    }
    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    internal static bool Live(SessionSnapshot s) => s.LinkState is LinkState.Connected or LinkState.Degraded;
    internal static bool Waiting(SessionSnapshot s) => s.LinkState is LinkState.Connecting or LinkState.Handshaking or LinkState.Reconnecting;
    internal static bool Active(StreamFlowState s) => s is StreamFlowState.ActiveAudible or StreamFlowState.ActiveSilent;
    internal static bool Started(StreamFlowState s) => Active(s) || s is StreamFlowState.Starting or StreamFlowState.WaitingAuth;
    private static string LinkLabel(LinkState state) => state switch
    {
        LinkState.Connected => "已连接", LinkState.Degraded => "信号不稳",
        LinkState.Connecting or LinkState.Handshaking or LinkState.Reconnecting => "等待手机", _ => "未连接"
    };
    internal static string Channel(TransportKind? kind) => kind switch
    {
        TransportKind.UsbAdb => "USB", TransportKind.LanUdp => "局域网", TransportKind.BtRfcomm => "蓝牙",
        TransportKind.UsbRndis => "USB 共享", _ => ""
    };
    private static string DeviceName(string? name) => string.IsNullOrWhiteSpace(name) ? "已配对手机" : name.Trim();
    private string ConnectedPhoneName(SessionSnapshot state) =>
        DeviceName(string.IsNullOrWhiteSpace(state.ConnectedDevice?.DeviceName) && activeTarget?.Kind == state.TransportKind
            ? activeTarget?.Name : state.ConnectedDevice?.DeviceName);
}
