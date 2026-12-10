using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MimiWire.Core.Audio;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private Grid? heroGrid, matrix;
    private Grid? hero;
    private ColumnDefinition? brandColumn;
    private BrandGraphic? homeBrand;
    private Border heroTint = null!, channelPill = null!;
    private TextBlock channelText = null!, heroState = null!, heroDetail = null!;
    private FrameworkElement idleControls = null!;
    private StackPanel connectionActions = null!, waitingActions = null!, rejoinActions = null!;
    private Button switchButton = null!, disconnectButton = null!, overflowButton = null!;
    private readonly InfoBar homeWarning = new() { Severity = InfoBarSeverity.Warning, IsClosable = false };
    private readonly InfoBar homeConnectionError = new() { Severity = InfoBarSeverity.Warning, IsClosable = true };
    private string warningKey = "";
    private readonly MixCard[] mix = new MixCard[4];
    private TextBlock[] directions = [];
    private Canvas waveCanvas = null!;
    private StackPanel wavePanel = null!;
    private Grid legend = null!;
    private readonly Rectangle[,] bars = new Rectangle[2, 48];
    private readonly ScaleTransform[,] barScale = new ScaleTransform[2, 48];
    private readonly Line[] baselines = new Line[2];
    private readonly float[,] waveHistory = new float[2, 48];
    private readonly float[] smoothed = new float[2];
    private int waveCursor, legendMask, waveDirections;
    private Ellipse sweep = null!;
    private string? homeSession;
    private bool narrowHome;
    private bool legendDegraded;
    private long lastWave;
    private long lastAudible;
    private string? homePreset;
    private int previousStreamMask;
    private Brush WaveInk(int side) => side == 1 ? waveSecondary :
        snapshot.LinkState == LinkState.Degraded ? Brush("SystemFillColorCautionBrush") : accent;

    private FrameworkElement BuildHome()
    {
        var pageBody = new StackPanel { Spacing = 16 };
        pageBody.Children.Add(Label("主页", 28, true));
        pageBody.Children.Add(homeConnectionError);
        heroGrid = new Grid { ColumnSpacing = 16, Padding = new Thickness(24, 19, 24, 19) };
        heroGrid.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star), MinWidth = 208 });
        heroGrid.ColumnDefinitions.Add(new() { Width = new GridLength(3, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(brandColumn = new() { Width = new GridLength(104) });
        hero = new Grid();
        var heroBase = Card(new Grid(), 0);
        hero.Children.Add(heroBase);
        hero.Children.Add(heroTint = WithCorners(new Border { BorderThickness = new Thickness(1), Background = accentTint }, 8));
        hero.Children.Add(heroGrid);
        hero.Height = 168;
        pageBody.Children.Add(hero);
        var left = new Grid { RowSpacing = 3 };
        left.RowDefinitions.Add(new() { Height = GridLength.Auto });
        left.RowDefinitions.Add(new() { Height = GridLength.Auto });
        left.RowDefinitions.Add(new() { Height = GridLength.Auto });
        left.RowDefinitions.Add(new());
        channelText = Label("", 12);
        channelText.Foreground = accent;
        channelPill = new Border { Background = accentTint, Padding = new Thickness(8, 2, 8, 2),
            Child = channelText, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = ChannelPillCorners };
        Place(left, channelPill);
        Place(left, heroState = Label("未连接", 28, true), row: 1);
        Place(left, heroDetail = Numeric(""), row: 2);
        heroDetail.Foreground = Brush("TextFillColorSecondaryBrush");
        switchButton = Button("切换通道 ▾", ShowSwitchFlyout);
        disconnectButton = Button("断开", () => _ = RunUiAsync(session.DisconnectAsync, "暂时无法断开连接"));
        overflowButton = Button("⋯", ShowOverflow);
        AutomationProperties.SetName(overflowButton, "更多连接操作");
        connectionActions = Actions(switchButton, disconnectButton, overflowButton);
        waitingActions = Actions(Button("取消", CancelConnection));
        rejoinActions = Actions(Button("重连原通道", Rejoin));
        Place(left, connectionActions, row: 3);
        Place(left, waitingActions, row: 3);
        Place(left, rejoinActions, row: 3);
        Place(heroGrid, left);
        idleControls = BuildConnectionPicker();
        Place(heroGrid, idleControls, 1);
        Place(heroGrid, BuildWave(), 1);
        homeBrand = new BrandGraphic(104, accent, microphoneInk: jitterInk) { VerticalAlignment = VerticalAlignment.Center };
        Place(heroGrid, homeBrand, 2);
        pageBody.Children.Add(homeWarning);
        matrix = Columns(2, 12);
        matrix.RowSpacing = 10;
        for (int i = 0; i < 6; i++) matrix.RowDefinitions.Add(new() { Height = GridLength.Auto });
        directions = [Secondary("手机 → 电脑"), Secondary("电脑 → 手机")];
        Place(matrix, directions[0]);
        Place(matrix, directions[1], row: 2);
        foreach (var label in directions) Grid.SetColumnSpan(label, 2);
        for (int i = 0; i < mix.Length; i++)
        {
            mix[i] = BuildMixCard(i);
            Place(matrix, mix[i].Card, i % 2, i < 2 ? 1 : 3);
        }
        pageBody.Children.Add(matrix);
        UpdateHome(snapshot);
        return pageBody;
    }

    private static StackPanel Actions(params UIElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    private void LayoutHome(double width)
    {
        if (matrix is null || heroGrid is null) return;
        narrowHome = width < 840;
        matrix.ColumnSpacing = narrowHome ? 0 : 12;
        matrix.ColumnDefinitions[1].Width = narrowHome ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        foreach (var label in directions) label.Visibility = Show(!narrowHome);
        for (int i = 0; i < mix.Length; i++)
        {
            Grid.SetColumn(mix[i].Card, narrowHome ? 0 : i % 2);
            Grid.SetRow(mix[i].Card, narrowHome ? i + 1 : i < 2 ? 1 : 3);
            mix[i].Subtitle.Text = narrowHome ? $"{(i < 2 ? "手机 → 电脑" : "电脑 → 手机")} · {StreamSubtitles[i]}" : StreamSubtitles[i];
        }
        heroGrid.ColumnSpacing = narrowHome ? 8 : 16;
        heroGrid.Padding = new Thickness(narrowHome ? 16 : 24, 19, narrowHome ? 16 : 24, 19);
    }

    private void UpdateHome(SessionSnapshot s)
    {
        if (heroGrid is null) return;
        bool live = Live(s), waiting = !live && (Waiting(s) || connecting), degraded = s.LinkState == LinkState.Degraded;
        heroState.Text = waiting ? "等待手机" : LinkLabel(s.LinkState);
        string detail = live ? ConnectedPhoneName(s) : waiting ? "请在手机上完成连接" : "";
        string? estimate = Latency(s, out string tooltip);
        if (live && estimate is not null) detail += $" · {estimate}";
        heroDetail.Text = detail;
        ToolTipService.SetToolTip(heroDetail, live && tooltip.Length > 0 ? tooltip : detail);
        channelText.Text = Channel(live || waiting ? s.TransportKind ?? SelectedChannel : SelectedChannel);
        channelPill.Visibility = Show(channelText.Text.Length > 0);
        heroTint.Background = highContrast ? null : heroGradient;
        heroTint.BorderBrush = degraded ? Brush("SystemFillColorCautionBrush") : accentOutline;
        connectionActions.Visibility = Show(live);
        switchButton.IsEnabled = !connecting;
        switchButton.Content = connecting ? "切换中…" : "切换通道 ▾";
        disconnectButton.IsEnabled = !connecting;
        overflowButton.IsEnabled = !connecting;
        waitingActions.Visibility = Show(waiting);
        rejoinActions.Visibility = Show(!live && !waiting && reconnectTarget is not null);
        idleControls.Visibility = Show(!live && !waiting);
        wavePanel.Visibility = Show(live || waiting);
        bool decorate = app.Settings.GetState().Settings.ShowBrandDecoration && !highContrast;
        homeBrand!.Visibility = Show(decorate);
        brandColumn!.Width = new GridLength(decorate ? 104 : 0);
        homeBrand.SetPose(degraded ? BrandPose.Degraded : live ? BrandPose.Connected : waiting ? BrandPose.Waiting : BrandPose.Sleeping,
            Root.ActualTheme == ElementTheme.Dark, decorate && PlayfulMotion && page == "home" && Root.IsLoaded, Brush("SystemFillColorCautionBrush"));
        UpdateIncomingAudioMotion(s);
        bool sameSession = homeSession == s.SessionId;
        if (homeSession != s.SessionId)
        {
            StopHomeDrawing();
            homeSession = s.SessionId;
        }
        int mask = ActiveMask(s);
        string preset = app.Settings.GetState().Settings.ActivePreset;
        if ((sameSession && (mask & ~previousStreamMask) != 0) || (homePreset is not null && homePreset != preset))
            homeBrand.Twitch();
        previousStreamMask = mask;
        homePreset = preset;
        UpdateWaveState(mask, waiting);
        UpdateMix(s);
        UpdateWarning(s);
    }

    private static string? Latency(SessionSnapshot s, out string tooltip)
    {
        tooltip = "";
        if (s.RttMs is not double rtt || !double.IsFinite(rtt) || rtt < 0) return null;
        var buffer = ReceiveBuffer(s);
        if (buffer is { } value)
        {
            tooltip = $"网络与缓冲估算 · {value.Name}";
            return $"≈ {rtt + value.Actual:0} ms";
        }
        return Active(s.PcSystem) || Active(s.PcMic) ? $"网络 {rtt:0} ms" : null;
    }

    private static (double Actual, double Target, string Name)? ReceiveBuffer(SessionSnapshot s)
    {
        if (Active(s.PhoneMedia) && s.ReceiverStats.TargetBufMs > 0)
            return (s.ReceiverStats.ActualBufMs, s.ReceiverStats.TargetBufMs, "手机声音");
        if (Active(s.PhoneMic) && s.MicReceiverStats.TargetBufMs > 0)
            return (s.MicReceiverStats.ActualBufMs, s.MicReceiverStats.TargetBufMs, "手机麦克风");
        return null;
    }

    private FrameworkElement BuildWave()
    {
        wavePanel = new StackPanel { Spacing = 4, MaxWidth = 285, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        waveCanvas = new Canvas { Height = 76, IsHitTestVisible = false };
        wavePanel.Children.Add(waveCanvas);
        for (int side = 0; side < 2; side++)
        {
            var line = new Line { Y1 = side == 0 ? 37.5 : 38.5, Y2 = side == 0 ? 37.5 : 38.5,
                Stroke = chartGridInk, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 4 } };
            baselines[side] = line;
            waveCanvas.Children.Add(line);
            for (int i = 0; i < 48; i++)
            {
                var bar = new Rectangle { Width = 3, Height = 34, RadiusX = 1.5, RadiusY = 1.5, Fill = WaveInk(side),
                    RenderTransformOrigin = new Windows.Foundation.Point(.5, side == 0 ? 1 : 0),
                    RenderTransform = barScale[side, i] = new ScaleTransform { ScaleY = 0 } };
                bars[side, i] = bar;
                Canvas.SetTop(bar, side == 0 ? 3 : 39);
                waveCanvas.Children.Add(bar);
            }
        }
        sweep = new Ellipse { Width = 7, Height = 7, Fill = accent, Visibility = Visibility.Collapsed };
        Canvas.SetTop(sweep, 34.5);
        waveCanvas.Children.Add(sweep);
        waveCanvas.SizeChanged += (_, args) =>
        {
            double width = args.NewSize.Width;
            for (int side = 0; side < 2; side++)
            {
                baselines[side].X2 = width;
                for (int i = 0; i < 48; i++) Canvas.SetLeft(bars[side, i], i * Math.Max(0, width - 3) / 47);
            }
        };
        legend = Columns(2, 6);
        legend.RowDefinitions.Add(new() { Height = GridLength.Auto });
        legend.RowDefinitions.Add(new() { Height = GridLength.Auto });
        wavePanel.Children.Add(legend);
        return wavePanel;
    }

    private static int ActiveMask(SessionSnapshot s) =>
        (Active(s.PhoneMedia) ? 1 : 0) | (Active(s.PhoneMic) ? 2 : 0) | (Active(s.PcSystem) ? 4 : 0) | (Active(s.PcMic) ? 8 : 0);

    private void UpdateWaveState(int mask, bool waiting)
    {
        if (waveCanvas is null) return;
        int directions = ((mask & 3) != 0 ? 1 : 0) | ((mask & 12) != 0 ? 2 : 0);
        for (int side = 0; side < 2; side++)
        {
            int flag = 1 << side;
            if ((directions & flag) == 0 && (waveDirections & flag) != 0) ClearWaveDirection(side);
            baselines[side].Visibility = Show((directions & flag) == 0 && (side == 0 || !waiting && directions != 0));
        }
        waveDirections = directions;
        sweep.Visibility = Show(waiting);
        if (waiting) Canvas.SetLeft(sweep, Math.Max(0, waveCanvas.ActualWidth - sweep.Width) / 2);
        bool degraded = snapshot.LinkState == LinkState.Degraded;
        if (legendMask != mask || legendDegraded != degraded)
        {
            legendMask = mask;
            legendDegraded = degraded;
            legend.Children.Clear();
            for (int i = 0; i < 4; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                int side = i / 2;
                var row = Actions(new Ellipse { Width = 6, Height = 6, Fill = WaveInk(side),
                    VerticalAlignment = VerticalAlignment.Center }, Secondary(StreamNames[i], 11));
                row.HorizontalAlignment = HorizontalAlignment.Center;
                Place(legend, row, i % 2, side);
            }
        }
    }

    private void AudioDrawingTick(DispatcherQueueTimer sender, object args) =>
        UpdateAudioDrawing(ReadWindowSnapshot(), Stopwatch.GetTimestamp(), drawing: true);

    private void UpdateIncomingAudioMotion(SessionSnapshot s)
    {
        if (homeBrand is null) return;
        bool animate = PlayfulMotion && page == "home" && homeBrand.IsLoaded &&
            homeBrand.Visibility == Visibility.Visible && Live(s);
        homeBrand.SetIncomingAudio(
            animate && s.PhoneMedia == StreamFlowState.ActiveAudible && !s.LocalMuted && s.LocalVolume > 0,
            animate && Active(s.PhoneMic) && !s.MicMuted && s.MicVolume > 0, immediate: !animate);
    }

    private void UpdateAudioDrawing(SessionSnapshot s, long now, bool drawing = false)
    {
        if (drawing) UpdateIncomingAudioMotion(s);
        if (closing || !visible || page != "home" || !Live(s) || s.SessionId != homeSession || ActiveMask(s) == 0)
        {
            if (audioDrawingClock.IsRunning || lastWave != 0) StopHomeDrawing();
            return;
        }
        if (reduceMotion)
        {
            if (!drawing) DrawMeters(s, now);
            if (drawing || !audioDrawingClock.IsRunning)
            {
                audioDrawingClock.Stop();
                DrawWaveform(s, ReadWindowWaveform(), now);
                audioDrawingClock.Start();
            }
            return;
        }
        if (!drawing && audioDrawingClock.IsRunning) return;
        var sample = ReadWindowWaveform();
        if (sample.PhoneToPcRms > .002f || sample.PcToPhoneRms > .002f ||
            s.PeakL > .002f || s.PeakR > .002f || s.MicPeakL > .002f || s.MicPeakR > .002f ||
            s.PcPeakL > .002f || s.PcPeakR > .002f || s.PcMicPeakL > .002f || s.PcMicPeakR > .002f)
            lastAudible = now;
        if (lastAudible == 0 || Stopwatch.GetElapsedTime(lastAudible, now).TotalSeconds > 1.7)
        {
            if (lastWave != 0) StopHomeDrawing();
            return;
        }
        if (!audioDrawingClock.IsRunning) audioDrawingClock.Start();
        DrawWaveform(s, sample, now);
        DrawMeters(s, now);
    }

    private void DrawWaveform(SessionSnapshot s, AudioWaveformSample sample, long now)
    {
        int mask = ActiveMask(s);
        double dt = lastWave == 0 ? .033 : Math.Min(.2, Stopwatch.GetElapsedTime(lastWave, now).TotalSeconds);
        lastWave = now;
        if (smokeAudio is not null) smokeWaveFrames++;
        ReadDirection(0, mask & 3, sample.PhoneToPcRms);
        ReadDirection(1, mask & 12, sample.PcToPhoneRms);
        waveCursor = (waveCursor + 1) % 48;
        if (PlayfulMotion) homeBrand?.Breathe(Math.Max(smoothed[0], smoothed[1]));
        void ReadDirection(int side, int active, float rms)
        {
            if (active == 0) return;
            float level = float.IsFinite(rms) ? Math.Clamp(rms, 0, 1) : 0;
            smoothed[side] = (float)FollowLevel(smoothed[side], level, dt, reduceMotion);
            waveHistory[side, waveCursor] = smoothed[side];
            var ink = WaveInk(side);
            for (int i = 0; i < 48; i++)
            {
                if (!ReferenceEquals(bars[side, i].Fill, ink)) bars[side, i].Fill = ink;
                barScale[side, i].ScaleY = waveHistory[side, (waveCursor + i + 1) % 48];
            }
        }
    }

    private void DrawMeters(SessionSnapshot s, long now)
    {
        int mask = ActiveMask(s);
        for (int i = 0; i < mix.Length; i++)
            if ((mask & (1 << i)) != 0)
                mix[i].Meter.Draw(i switch { 0 => (s.PeakL, s.PeakR), 1 => (s.MicPeakL, s.MicPeakR),
                    2 => (s.PcPeakL, s.PcPeakR), _ => (s.PcMicPeakL, s.PcMicPeakR) }, now, reduceMotion);
    }

    private void ClearWaveDirection(int side)
    {
        smoothed[side] = 0;
        if (waveCanvas is null) return;
        for (int i = 0; i < 48; i++)
        {
            waveHistory[side, i] = 0;
            barScale[side, i].ScaleY = 0;
        }
    }

    private void StopHomeDrawing()
    {
        audioDrawingClock.Stop();
        waveCursor = waveDirections = 0;
        lastWave = lastAudible = 0;
        homeBrand?.Breathe(0);
        ClearWaveDirection(0);
        ClearWaveDirection(1);
        foreach (var card in mix) card?.Meter.Reset();
    }

    internal static double FollowLevel(double current, double target, double seconds, bool immediate) =>
        immediate ? target : target + (current - target) * Math.Exp(-seconds / (target > current ? .018 : .14));

    private void UpdateWarning(SessionSnapshot s)
    {
        string key = s.PcSpeakerRestorePending ? $"restore:{s.PcSpeakerRestorePendingReason}"
            : s.PcSourceMuteConflictsWithStream1 ? "speaker"
            : selectedTarget?.RouteWarning == true || activeTarget?.RouteWarning == true ? "route"
            : s.S1EndpointLost is { FellBackToSystemDefault: false } ? "output" : "";
        if (warningKey == key) return;
        warningKey = key;
        homeWarning.IsOpen = key.Length > 0;
        homeWarning.ActionButton = null;
        if (!homeWarning.IsOpen) return;
        if (s.PcSpeakerRestorePending)
        {
            homeWarning.Title = "扬声器恢复待确认";
            homeWarning.Message = s.PcSpeakerRestorePendingReason == PcSpeakerRestorePendingReason.JournalCleanupFailed
                ? "扬声器恢复记录暂时无法清除。" : "暂时无法恢复扬声器音量。";
            homeWarning.ActionButton = Button("打开声音设置", () => OpenUri("ms-settings:sound"));
        }
        else if (key == "speaker")
        {
            homeWarning.Title = "电脑扬声器未静音";
            homeWarning.Message = "手机声音也在用这个扬声器播放。";
            homeWarning.ActionButton = Button("换个输出设备", () => { mix[0].Device!.Focus(FocusState.Programmatic); mix[0].Device!.IsDropDownOpen = true; });
            homeWarning.Content = Actions(Button("不再静音电脑", () => _ = CommitAsync(new(MutePcSpeakersWhenStreaming: false))));
            return;
        }
        else if (key == "route")
        {
            homeWarning.Title = "电脑可能会使用手机流量上网";
            homeWarning.Message = "";
        }
        else
        {
            homeWarning.Title = "输出设备已断开";
            homeWarning.Message = "手机声音已停止播放。";
            homeWarning.ActionButton = Button("改用系统默认", SwitchOutputToDefault);
        }
        homeWarning.Content = null;
    }
}
