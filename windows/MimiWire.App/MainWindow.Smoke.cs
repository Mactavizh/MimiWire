using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MimiWire.Core.Config;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private SessionSnapshot? smokeAudio;
    private AudioWaveformSample smokeWaveform;
    private int smokeWaveFrames, smokeConcurrentWaveFrames;

    private SessionSnapshot ReadWindowSnapshot() => smokeAudio ?? session.GetSnapshot();
    private AudioWaveformSample ReadWindowWaveform() => smokeAudio is null ? session.GetWaveformSample() : smokeWaveform;

    private sealed record AppearanceStressResult(bool Passed, int Cycles, int WaveFrames, int PopupWaveFrames,
        bool IncomingAudioChecked, bool SmoothChartsChecked, string? Failure);

    private async Task<bool> CheckSmokeNativeAccentAsync()
    {
        var slider = WithNativeAccent(new Slider { Value = 50 }, "Slider");
        var check = WithNativeAccent(new CheckBox { IsChecked = true }, "CheckBox");
        var toggle = Switch("强调色");
        toggle.IsOn = true;
        var combo = Combo(["一", "二"], "强调色");
        combo.SelectedIndex = 0;
        var controls = new StackPanel { Children = { slider, check, toggle, combo } };
        pageFrame.Children.Insert(0, controls);
        try
        {
            foreach (var (mode, rgb) in new[] { (AccentMode.System, 0u), (AccentMode.Iris, 0xC8BFFFu), (AccentMode.Bay, 0xA6C8FFu),
                (AccentMode.Teal, 0x82DBC8u), (AccentMode.Coral, 0xFFB49Bu) })
            {
                App.SmokeStage = $"native accent {mode}";
                if (!await SetSmokeAppearanceAsync(new(AccentMode: mode))) return false;
                var expected = highContrast ? systemUi.UIElementColor(Windows.UI.ViewManagement.UIElementType.Highlight)
                    : mode == AccentMode.System ? systemUi.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight2) : Rgb(rgb);
                Root.UpdateLayout();
                bool Map(string key, Brush? brush) => brush is SolidColorBrush color && color.Color == expected
                    || RecordAccentFailure(key, brush);
                if (!Map("navigation indicator", Part<Rectangle>((NavigationViewItem)Nav.SelectedItem, "SelectionIndicator")?.Fill) ||
                    !Map("slider track", Part<Rectangle>(slider, "HorizontalDecreaseRect")?.Fill) ||
                    !Map("slider thumb", Part<Ellipse>(slider, "SliderInnerThumb")?.Fill) ||
                    !Map("check box", Part<Rectangle>(check, "NormalRectangle")?.Fill) ||
                    !Map("toggle", Part<Rectangle>(toggle, "SwitchKnobBounds")?.Fill))
                    return false;

                combo.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                combo.IsDropDownOpen = true;
                await Task.Delay(80);
                var item = combo.ContainerFromIndex(0);
                bool pillMatches = item is not null && Map("combo box", Part<Rectangle>(item, "Pill")?.Fill);
                combo.IsDropDownOpen = false;
                if (!pillMatches) return false;
            }
            return true;
        }
        finally
        {
            combo.IsDropDownOpen = false;
            pageFrame.Children.Remove(controls);
        }

        static bool RecordAccentFailure(string key, Brush? brush)
        {
            App.SmokeStage += $" ({key}, {((brush as SolidColorBrush)?.Color.ToString() ?? "missing")})";
            return false;
        }

        static T? Part<T>(DependencyObject element, string name) where T : FrameworkElement
        {
            if (element is T part && part.Name == name) return part;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                if (Part<T>(VisualTreeHelper.GetChild(element, i), name) is { } match) return match;
            return null;
        }
    }

    private async Task<AppearanceStressResult> CheckSmokeAppearanceStressAsync()
    {
        int cycles = 0;
        bool incomingChecked = false, smoothChecked = false;
        AppearanceStressResult Result(string? failure = null) =>
            new(failure is null, cycles, smokeWaveFrames, smokeConcurrentWaveFrames, incomingChecked, smoothChecked, failure);
        if (!IsUiLoaded || appearanceCombos.Count < 3) return Result("外观控件未加载");
        var theme = appearanceCombos[0];
        var backdrop = appearanceCombos[2];
        var initialAppearance = app.Settings.GetState().Settings;
        theme.SelectedIndex = (int)initialAppearance.ThemeMode;
        backdrop.SelectedIndex = (int)initialAppearance.WindowBackdropMode;
        ThemeMode[] themes = [ThemeMode.Dark, ThemeMode.System, ThemeMode.Light];
        WindowBackdropMode[] backdrops = [WindowBackdropMode.Acrylic, WindowBackdropMode.FrostedGlass, WindowBackdropMode.Mica, WindowBackdropMode.Solid];
        string[] targets = ["presets", "diagnostics", "settings", "about", "home"];
        smokeAudio = new SessionSnapshot
        {
            LinkState = LinkState.Connected, TransportKind = TransportKind.LanUdp, SessionId = "smoke-appearance",
            PhoneMedia = StreamFlowState.ActiveAudible, PhoneMic = StreamFlowState.ActiveAudible,
            PeakL = .42f, PeakR = .37f, MicPeakL = .16f, MicPeakR = .14f, RttMs = 15,
            ReceiverStats = new() { ActualBufMs = 28, TargetBufMs = 40, JitterMs = 3 }
        };
        smokeWaveform = new(.44f, 0, .33f, 0, .11f, 0, true);
        var audio = DispatcherQueue.CreateTimer();
        audio.Interval = TimeSpan.FromMilliseconds(33);
        audio.Tick += SimulateAudio;
        audio.Start();
        try
        {
            Navigate("home");
            await Task.Delay(140);
            if (!audioDrawingClock.IsRunning || lastWave == 0 || !waveHistory.Cast<float>().Any(level => level > 0))
                return Result("主页波形没有绘制");
            if (PlayfulMotion && app.Settings.GetState().Settings.ShowBrandDecoration)
            {
                incomingChecked = CheckSmokeIncomingAudio();
                if (!incomingChecked) return Result("猫耳接收动效方向或静音状态不符");
            }
            for (int i = 0; i < themes.Length * backdrops.Length; i++)
            {
                Navigate("settings");
                if (homeBrand is { MusicNotesVisible: true } or { MicPulsesVisible: true } || audioDrawingClock.IsRunning)
                    return Result("离开主页后音频动画仍在运行");
                var requestedTheme = themes[i % themes.Length];
                var requestedBackdrop = backdrops[i % backdrops.Length];
                App.SmokeStage = $"stress cycle {i + 1}, {requestedTheme}, {requestedBackdrop}, popup";
                var previousTheme = Root.RequestedTheme;
                var previousContrast = contrastRow!.Visibility;
                var previousBackdrop = Material;
                var combo = i % 2 == 0 ? theme : backdrop;
                Root.UpdateLayout();
                combo.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                combo.Focus(FocusState.Programmatic);
                await Task.Delay(45);
                combo.IsDropDownOpen = true;
                if (!combo.IsDropDownOpen) return Result("下拉列表没有打开");
                // Let the audio clock tick while the popup is open before changing the selection.
                await Task.Delay(100);
                theme.SelectedIndex = (int)requestedTheme;
                backdrop.SelectedIndex = (int)requestedBackdrop;
                if (Root.RequestedTheme != previousTheme || contrastRow.Visibility != previousContrast || Material != previousBackdrop)
                    return Result("外观在 SelectionChanged 栈内发生变化");
                // Keep the popup open long enough for low-priority work and a simulated audio frame.
                await Task.Delay(60);
                if (combo.IsDropDownOpen &&
                    (Root.RequestedTheme != previousTheme || contrastRow.Visibility != previousContrast || Material != previousBackdrop))
                    return Result("下拉列表关闭前已更改外观");
                combo.IsDropDownOpen = false;
                App.SmokeStage = $"stress cycle {i + 1}, {requestedTheme}, {requestedBackdrop}, apply";
                if (!await WaitForAppearanceAsync(requestedTheme, requestedBackdrop))
                    return Result($"关闭下拉列表后外观未生效（{requestedTheme}, {requestedBackdrop}）");
                if (previousBackdrop is { IsAttached: true } && previousBackdrop.Mode != requestedBackdrop)
                    return Result("切换背景后旧背景控制器仍在挂载");

                foreach (string target in targets)
                {
                    App.SmokeStage = $"stress cycle {i + 1}, page {target}";
                    Navigate(target);
                    bool settingsPage = target is "settings" or "about";
                    var host = settingsPage ? SettingsPageHost : PageHost;
                    var hiddenHost = settingsPage ? PageHost : SettingsPageHost;
                    if (page != target || pageFrame.Children.Count != 2 || pageFrame.Children[0] != pages[target] ||
                        host.Children.Count != 1 || host.Children[0] != pageFrame || hiddenHost.Children.Count != 0 ||
                        host.Visibility != Visibility.Visible || hiddenHost.Visibility != Visibility.Collapsed ||
                        Nav.SelectedItem is not NavigationViewItem selected || (string)selected.Tag != (settingsPage ? "settings" : target))
                        return Result($"快速切页后页面状态不符（{target}）");
                }
                AnimatePage("about");
                AnimatePage("about");
                await Task.Delay(70);
                if (!pages["home"].IsLoaded || !double.IsFinite(pageFrame.Opacity))
                    return Result("连续切页后主页或动画状态不符");
                cycles++;
            }
            App.SmokeStage = "smooth diagnostics";
            if (systemUi.AnimationsEnabled && !highContrast)
            {
                smoothChecked = await CheckSmokeSmoothDiagnosticsAsync();
                if (!smoothChecked) return Result("平滑诊断图表没有连续绘制或离页后未停止");
            }
            return smokeWaveFrames >= 30 && smokeConcurrentWaveFrames >= 12 ? Result() : Result("模拟音频帧不足");
        }
        finally
        {
            audio.Stop();
            audio.Tick -= SimulateAudio;
            smokeAudio = null;
            if (!closing)
            {
                theme.IsDropDownOpen = backdrop.IsDropDownOpen = false;
                Navigate("home");
                Poll();
            }
        }

        void SimulateAudio(DispatcherQueueTimer sender, object args)
        {
            long now = Stopwatch.GetTimestamp();
            float rms = .36f + .12f * (float)Math.Sin(Stopwatch.GetElapsedTime(0, now).TotalSeconds * 12);
            smokeWaveform = new(rms, 0, rms * .75f, 0, rms * .25f, 0, true);
            if (page == "home" || closing || smokeAudio is null) return;
            // Draw the cached home waveform during popup and page changes, even though it is offscreen.
            if (theme.IsDropDownOpen || backdrop.IsDropDownOpen) smokeConcurrentWaveFrames++;
            DrawWaveform(smokeAudio, smokeWaveform, now);
        }
    }

    private async Task<bool> WaitForAppearanceAsync(ThemeMode theme, WindowBackdropMode backdrop)
    {
        var requested = highContrast ? ElementTheme.Default : theme switch
        {
            ThemeMode.Dark => ElementTheme.Dark, ThemeMode.Light => ElementTheme.Light, _ => ElementTheme.Default
        };
        long start = Stopwatch.GetTimestamp();
        while (!closing && Stopwatch.GetElapsedTime(start).TotalSeconds < 1)
        {
            var selected = app.Settings.GetState().Settings;
            bool attached = !highContrast && WindowMaterial.IsSupported(backdrop) ?
                HasBackdrop(backdrop) : Material is null && windowSurface.Color.A == 255;
            if (selected.ThemeMode == theme && selected.WindowBackdropMode == backdrop && Root.RequestedTheme == requested &&
                contrastRow?.Visibility == Show(Root.ActualTheme == ElementTheme.Dark) && attached &&
                !applyingAppearance &&
                (requested == ElementTheme.Default || Root.ActualTheme == requested))
                return true;
            await Task.Delay(16);
        }
        return false;
    }

    private bool CheckSmokeIncomingAudio()
    {
        var receiving = smokeAudio!;
        bool both = homeBrand!.MusicNotesVisible && homeBrand.MicPulsesVisible;
        UpdateIncomingAudioMotion(receiving with { LocalMuted = true });
        bool muted = !homeBrand.MusicNotesVisible && homeBrand.MicPulsesVisible;
        UpdateIncomingAudioMotion(receiving with
        {
            PhoneMedia = StreamFlowState.Off, PhoneMic = StreamFlowState.Off,
            PcSystem = StreamFlowState.ActiveAudible, PcMic = StreamFlowState.ActiveAudible
        });
        bool sendingOnly = !homeBrand.MusicNotesVisible && !homeBrand.MicPulsesVisible;
        UpdateIncomingAudioMotion(receiving);
        return both && muted && sendingOnly;
    }

    private async Task<bool> CheckSmokeSmoothDiagnosticsAsync()
    {
        Navigate("diagnostics");
        UpdateLayout();
        await Task.Delay(50);
        ClearCharts();
        var live = smokeAudio!;
        UpdateDiagnostics(new SessionSnapshot { LinkState = live.LinkState, SessionId = live.SessionId });
        if (diagnosticRenderingSubscribed) return false;
        ClearCharts();
        UpdateDiagnostics(live);
        UpdateDiagnostics(live with { RttMs = 38 });
        lastChart = Stopwatch.GetTimestamp();
        var curve = networkPlot!.Children.OfType<Polyline>().FirstOrDefault(line =>
            line.Visibility == Visibility.Visible && ReferenceEquals(line.Stroke, networkPlot.PrimaryInk));
        if (curve is null || curve.Points.Count < 2 || !diagnosticRenderingSubscribed) return false;
        var first = curve.Points[^1];
        await Task.Delay(140);
        var next = curve.Points[^1];
        bool slopes = next.X < first.X && next.Y < first.Y && diagnosticSamples.Count == 2;
        Navigate("home");
        return slopes && !diagnosticRenderingSubscribed && diagnosticSamples.Count == 0;
    }
}
