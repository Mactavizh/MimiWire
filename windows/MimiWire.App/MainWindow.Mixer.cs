using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MimiWire.Core.Audio;
using MimiWire.Core.Session;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    internal static readonly string[] StreamNames = ["手机声音", "手机麦克风", "电脑声音", "电脑麦克风"];
    private static readonly string[] StreamSubtitles = ["在电脑上播放", "作为电脑麦克风", "在手机上播放", "在手机上监听或录音"];
    private static readonly string[] StreamIcons = ["\uE8EA", "\uE720", "\uE7F4", "\uE720"];
    private bool updatingMix, updatingDevices, endpointError;
    private int endpointCount, inventoryVersion;
    private bool refreshInFlight;
    private readonly bool[] mixBusy = new bool[4];
    private readonly string?[] deviceSelections = new string?[4];
    private readonly string?[][] deviceIds = [[], [], [], []];
    private readonly string?[] lockedDeviceLabels = new string?[4];
    private bool hasCable;

    private sealed record MixCard(Border Card, Border Icon, TextBlock Subtitle, TextBlock Badge, StereoMeter Meter, ToggleSwitch? Toggle,
        Button? Stop, FrameworkElement? Volume, Slider? Slider, TextBlock? Percent, Button? Mute, ComboBox? Device,
        Border? LockedDevice, TextBlock? LockedDeviceText, Button? Guidance, FrameworkElement? Problem, TextBlock? ProblemText,
        FrameworkElement? Mode, FrameworkElement? LockedModePanel, TextBlock? LockedMode, CheckBox? Silence);

    private MixCard BuildMixCard(int index)
    {
        bool receiver = index < 2;
        var body = new Grid { RowSpacing = 10 };
        foreach (int height in new[] { 48, 28, 36, 32 }) body.RowDefinitions.Add(new() { Height = new GridLength(height) });
        var subtitle = Secondary(StreamSubtitles[index]);
        var title = Label(StreamNames[index], 15, true);
        var badge = Secondary("", 11);
        var badgePill = WithCorners(new Border { Background = accentTint, Padding = new Thickness(6, 1, 6, 1),
            HorizontalAlignment = HorizontalAlignment.Left, Child = badge }, 9);
        badge.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => badgePill.Visibility = Show(badge.Text.Length > 0));
        badgePill.Visibility = Visibility.Collapsed;
        var titleRow = new Grid { ColumnSpacing = 6 };
        titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new());
        Place(titleRow, title);
        Place(titleRow, badgePill, 1);
        var heading = new StackPanel { Children = { titleRow, subtitle }, VerticalAlignment = VerticalAlignment.Center };
        var icon = WithCorners(new Border { Width = 36, Height = 36, Background = neutralTint,
            VerticalAlignment = VerticalAlignment.Center, Child = Glyph(StreamIcons[index]) }, 8);
        ((FontIcon)icon.Child).Foreground = Brush("TextFillColorSecondaryBrush");
        var headingGroup = new Grid { ColumnSpacing = 8 };
        headingGroup.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        headingGroup.ColumnDefinitions.Add(new());
        Place(headingGroup, icon);
        Place(headingGroup, heading, 1);
        headingGroup.VerticalAlignment = VerticalAlignment.Center;
        var actions = Actions();
        actions.VerticalAlignment = VerticalAlignment.Center;
        ToggleSwitch? toggle = index == 0 ? null : Switch($"开启{StreamNames[index]}");
        if (toggle is not null)
        {
            toggle.Toggled += (_, _) =>
            {
                if (!updatingMix && !closing) _ = ChangeStreamAsync(index, toggle.IsOn);
            };
            actions.Children.Add(toggle);
        }
        Button? stop = index == 0 ? Button("停止", () => _ = ChangeStreamAsync(0, false)) : null;
        if (stop is not null) actions.Children.Add(stop);
        Button? guidance = index == 1 ? Button("去设置", GoToVirtualCableSettings) : null;
        if (guidance is not null) actions.Children.Add(guidance);
        Place(body, Split(headingGroup, actions));

        var meter = new StereoMeter(accent, Brush("SystemFillColorCriticalBrush"), Brush("ControlStrokeColorDefaultBrush"));
        Place(body, meter, row: 1);
        Slider? slider = null;
        TextBlock? percent = null;
        Button? mute = null;
        FrameworkElement? volume = null;
        if (receiver)
        {
            slider = new Slider { Minimum = 0, Maximum = 200, StepFrequency = 1, TickFrequency = 100,
                IsThumbToolTipEnabled = false,
                TickPlacement = Microsoft.UI.Xaml.Controls.Primitives.TickPlacement.BottomRight, VerticalAlignment = VerticalAlignment.Center };
            WithNativeAccent(slider, "Slider");
            AutomationProperties.SetName(slider, $"{StreamNames[index]}音量");
            percent = Numeric("100%");
            percent.Width = 45;
            percent.TextAlignment = TextAlignment.Right;
            mute = Button(Glyph("\uE767"), () =>
            {
                var now = session.GetSnapshot();
                if (index == 0) session.SetLocalMuted(!now.LocalMuted);
                else session.SetMicMuted(!now.MicMuted);
                UpdateHome(session.GetSnapshot());
            });
            AutomationProperties.SetName(mute, "静音");
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Place(row, mute);
            Place(row, slider, 1);
            Place(row, percent, 2);
            row.VerticalAlignment = VerticalAlignment.Center;
            volume = row;
            Place(body, volume, row: 2);
            bool pointerEditing = false;
            slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => pointerEditing = true), true);
            slider.PointerCaptureLost += (_, _) => pointerEditing = false;
            slider.PointerCanceled += (_, _) => pointerEditing = false;
            slider.ValueChanged += (_, args) =>
            {
                if (updatingMix || closing) return;
                double value = args.NewValue;
                if (pointerEditing && value is >= 96 and <= 104 && value != 100)
                {
                    slider.Value = 100;
                    return;
                }
                percent.Text = $"{value:0}%";
                if (index == 0) session.SetLocalVolume((float)(value / 100));
                else session.SetMicVolume((float)(value / 100));
                _ = CommitAsync(index == 0 ? new(PhoneMediaVolume: (float)(value / 100)) : new(PhoneMicVolume: (float)(value / 100)), debounce: true);
            };
        }
        ComboBox? device = null;
        Border? lockedDevice = null;
        TextBlock? lockedDeviceText = null, problemText = null, lockedMode = null;
        FrameworkElement? problem = null, mode = null, lockedModePanel = null;
        CheckBox? silence = null;
        if (index is 0 or 1 or 3)
        {
            string deviceLabel = index == 0 ? "输出" : index == 1 ? "虚拟声卡" : "来源";
            device = Combo([], deviceLabel);
            device.SelectionChanged += (_, _) =>
            {
                if (!closing && !updatingDevices && device.SelectedIndex >= 0 && device.SelectedIndex < deviceIds[index].Length)
                    _ = SelectAudioDeviceAsync(index, deviceIds[index][device.SelectedIndex]);
            };
            var host = new Grid();
            host.Children.Add(device);
            if (index == 3)
            {
                lockedDeviceText = Secondary("");
                lockedDevice = Card(Split(lockedDeviceText, Glyph("\uE72E", 14)), 6);
                host.Children.Add(lockedDevice);
            }
            var deviceRow = new Grid { ColumnSpacing = 8 };
            deviceRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            deviceRow.ColumnDefinitions.Add(new());
            Place(deviceRow, Secondary(deviceLabel));
            Place(deviceRow, host, 1);
            if (index == 1)
            {
                var choice = Actions(Button("降噪", () => SetMicMode(0)), Button("原始", () => SetMicMode(1)));
                lockedMode = Label("", 12);
                var lockBody = Actions(Glyph("\uE72E", 14), lockedMode);
                lockedModePanel = lockBody;
                var modes = new Grid();
                modes.Children.Add(choice);
                modes.Children.Add(lockBody);
                mode = choice;
                Place(body, Split(deviceRow, modes), row: 3);
                ToolTipService.SetToolTip(device, "在会议或录制应用中选择 CABLE Output。");
            }
            else if (index == 3)
                Place(body, Split(deviceRow, Secondary("音量在手机上调节")), row: 3);
            else Place(body, deviceRow, row: 3);
        }
        if (index < 2)
        {
            problemText = Secondary("");
            var action = index == 0 ? Button("改用系统默认", SwitchOutputToDefault)
                : Button("获取 VB-Cable", () => OpenUri("https://vb-audio.com/Cable/"));
            problem = Split(problemText, action);
            Place(body, problem, row: 2);
        }
        if (index == 2)
        {
            silence = WithNativeAccent(new CheckBox { Content = "推送时静音电脑扬声器", MinWidth = 0 }, "CheckBox");
            silence.Click += (_, _) =>
            {
                if (!updatingMix && !closing) _ = CommitAsync(new(MutePcSpeakersWhenStreaming: silence.IsChecked == true));
            };
            Place(body, Split(silence, Secondary("音量在手机上调节")), row: 3);
        }
        return new(Card(body, 18), icon, subtitle, badge, meter, toggle, stop, volume, slider, percent, mute,
            device, lockedDevice, lockedDeviceText, guidance, problem, problemText, mode, lockedModePanel, lockedMode, silence);
    }

    private void SetMicMode(int mode)
    {
        if (Started(session.GetSnapshot().PhoneMic)) return;
        app.MicProcessingIndex = mode;
        UpdateMix(session.GetSnapshot());
    }

    private void UpdateMix(SessionSnapshot s)
    {
        StreamFlowState[] states = [s.PhoneMedia, s.PhoneMic, s.PcSystem, s.PcMic];
        bool connected = Live(s);
        updatingMix = true;
        try
        {
            for (int i = 0; i < mix.Length; i++)
            {
                var m = mix[i];
                bool active = Active(states[i]), started = Started(states[i]);
                if (i == 0)
                {
                    string subtitle = (narrowHome ? "手机 → 电脑 · " : "") + StreamSubtitles[0];
                    if (active) subtitle += s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent ? " · Root 模式" : " · 标准模式";
                    if (m.Subtitle.Text != subtitle) m.Subtitle.Text = subtitle;
                }
                if (!active && m.Meter.Visibility == Visibility.Visible) m.Meter.Reset();
                SetFlowContentVisibility(m.Meter, active, connected);
                m.Card.BorderBrush = active ? accentTint : Brush("CardStrokeColorDefaultBrush");
                m.Icon.Background = active ? accentTint : neutralTint;
                ((FontIcon)m.Icon.Child).Foreground = active ? accent : Brush("TextFillColorSecondaryBrush");
                if (m.Stop is not null) m.Stop.Visibility = Show(active && !mixBusy[i]);
                if (m.Toggle is not null)
                {
                    m.Toggle.IsOn = started;
                    m.Toggle.IsEnabled = connected && !mixBusy[i];
                }
                string badge = states[i] switch
                {
                    StreamFlowState.WaitingAuth => i == 0 ? "已暂停 · 等待手机授权" : "等待手机授权",
                    StreamFlowState.Starting => "正在启动",
                    StreamFlowState.ActiveSilent => "静音",
                    StreamFlowState.ActiveAudible => "传输中",
                    StreamFlowState.ErrorRecoverable or StreamFlowState.ErrorActionRequired => "暂不可用",
                    _ => i == 0 ? "待机" : ""
                };
                if (i == 2)
                {
                    badge = s.PcSpeakerRestorePending ? "扬声器恢复待确认" : s.PcSourceMuteConflictsWithStream1 ? "静音已暂停" :
                        s.PcSpeakerMutedByMimiWire ? "已静音电脑扬声器" : badge;
                    m.Silence!.IsChecked = app.Settings.GetState().Settings.MutePcSpeakersWhenStreaming;
                }
                if (m.Badge.Text != badge) m.Badge.Text = badge;
                if (i == 1)
                {
                    bool invalid = s.VirtualMicEndpointState != VirtualMicEndpointState.Ready;
                    m.Toggle!.Visibility = Show(!invalid);
                    m.Guidance!.Visibility = Show(invalid);
                    m.Device!.IsEnabled = !mixBusy[i];
                    SetProblem(m, !active && invalid, s.VirtualMicEndpointState switch
                    {
                        VirtualMicEndpointState.NotSelected => "未选择虚拟声卡",
                        VirtualMicEndpointState.Disconnected => "虚拟声卡已断开",
                        VirtualMicEndpointState.Unrecognized => "未识别的虚拟声卡", _ => ""
                    }, !hasCable);
                    m.Mode!.Visibility = Show(!started);
                    m.LockedModePanel!.Visibility = Show(started);
                    m.LockedMode!.Text = s.PhoneMicProcessing switch { "voice" => "降噪", "raw" => "原始", _ => "由手机设置" };
                    var choices = ((StackPanel)m.Mode).Children;
                    for (int j = 0; j < choices.Count; j++) ((Button)choices[j]).BorderBrush = j == app.MicProcessingIndex ? accent : null;
                }
                if (i == 0)
                    SetProblem(m, s.S1EndpointLost is { FellBackToSystemDefault: false }, "输出设备已断开", true);
                if (m.Volume is not null)
                {
                    SetFlowContentVisibility(m.Volume, active && m.Problem?.Visibility != Visibility.Visible, connected);
                    var settings = app.Settings.GetState().Settings;
                    double volume = Math.Round((i == 0 ? settings.PhoneMediaVolume : settings.PhoneMicVolume) * 100);
                    if (m.Slider!.Value != volume) m.Slider.Value = volume;
                    m.Percent!.Text = $"{volume:0}%";
                    bool muted = i == 0 ? s.LocalMuted : s.MicMuted;
                    ((FontIcon)m.Mute!.Content).Glyph = muted ? "\uE74F" : "\uE767";
                    AutomationProperties.SetName(m.Mute, muted ? "取消静音" : "静音");
                }
                if (i == 3)
                {
                    m.Device!.Visibility = Show(!started);
                    m.LockedDevice!.Visibility = Show(started);
                    m.LockedDeviceText!.Text = lockedDeviceLabels[i] ?? "跟随系统默认";
                }
            }
        }
        finally { updatingMix = false; }
    }

    private static void SetProblem(MixCard card, bool show, string text, bool showAction)
    {
        card.Problem!.Visibility = Show(show);
        card.ProblemText!.Text = text;
        ((Grid)card.Problem).Children[1].Visibility = Show(showAction);
    }

    private async Task ChangeStreamAsync(int index, bool start)
    {
        if (closing || mixBusy[index]) return;
        mixBusy[index] = true;
        try
        {
            await RunUiAsync(() => (index, start) switch
            {
                (0, _) => session.StopPhoneMediaAsync(), (1, true) => session.StartPhoneMicAsync(app.MicProcessingIndex == 0 ? "voice" : "raw"),
                (1, false) => session.StopPhoneMicAsync(), (2, true) => session.StartPcAudioAsync(), (2, false) => session.StopPcAudioAsync(),
                (3, true) => session.StartPcMicAsync(), _ => session.StopPcMicAsync()
            }, $"暂时无法{(start ? "开启" : "停止")}{StreamNames[index]}");
        }
        finally
        {
            if (!closing) { mixBusy[index] = false; UpdateHome(session.GetSnapshot()); }
        }
    }

    private void InventoryChanged(object? sender, AudioDeviceInventoryChange args)
    {
        Interlocked.Increment(ref inventoryVersion);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || !visible) return;
            if (page == "home") _ = RefreshAudioDevicesAsync();
            if (page == "settings") _ = RefreshVirtualCableRowAsync();
        });
    }

    private async Task RefreshAudioDevicesAsync()
    {
        if (closing || page != "home" || !visible || refreshInFlight) return;
        refreshInFlight = true;
        try
        {
            int version;
            do
            {
                version = Volatile.Read(ref inventoryVersion);
                var inputs = session.EnumeratePcMicEndpointsAsync(lifetime.Token);
                var virtualDevices = WasapiRenderer.DetectVirtualMicEndpointsAsync(lifetime.Token);
                await Task.WhenAll(inputs, virtualDevices);
                if (closing || page != "home" || !visible) return;
                if (version != Volatile.Read(ref inventoryVersion)) continue;
                var outputs = virtualDevices.Result.Select(device => device.RenderEndpoint).ToArray();
                var captures = inputs.Result;
                endpointCount = outputs.Length;
                endpointError = false;
                deviceSelections[0] = app.SelectedEndpointId;
                deviceSelections[1] = app.SelectedMicEndpointId;
                deviceSelections[3] = app.SelectedPcMicEndpointId;
                updatingDevices = true;
                try
                {
                    FillDevices(0, outputs.Select(d => (d.EndpointId, d.FriendlyName)), "跟随系统默认");
                    var cables = virtualDevices.Result.Where(d => d.IsKnownVirtualCable).Select(d => d.RenderEndpoint).ToArray();
                    hasCable = cables.Length > 0;
                    FillDevices(1, cables.Select(d => (d.EndpointId, d.FriendlyName)), "选择虚拟声卡");
                    if (deviceSelections[1] is { } saved && outputs.FirstOrDefault(d => d.EndpointId == saved) is { } previous &&
                        !cables.Any(d => d.EndpointId == saved))
                        FillDevices(1, cables.Append(previous).Select(d => (d.EndpointId, d.FriendlyName)), "选择虚拟声卡");
                    FillDevices(3, captures.Select(d => (d.EndpointId, d.FriendlyName)), "跟随系统默认");
                }
                finally { updatingDevices = false; }
            } while (version != Volatile.Read(ref inventoryVersion));
        }
        catch (Exception)
        {
            if (!closing) endpointError = true;
        }
        finally { refreshInFlight = false; }
    }

    private void FillDevices(int index, IEnumerable<(string Id, string Name)> choices, string empty)
    {
        var devices = choices.ToList();
        var selected = deviceSelections[index];
        int match = devices.FindIndex(item => string.Equals(item.Id, selected, StringComparison.OrdinalIgnoreCase));
        if (selected is not null && match < 0)
        {
            match = devices.Count;
            devices.Add((selected, "原设备已断开"));
        }
        var combo = mix[index].Device!;
        deviceIds[index] = [null, ..devices.Select(item => item.Id)];
        combo.ItemsSource = new[] { empty }.Concat(devices.Select(item => item.Name)).Select(name =>
        {
            var item = Label(name);
            ToolTipService.SetToolTip(item, name);
            return item;
        }).ToArray();
        combo.SelectedIndex = match + 1;
        lockedDeviceLabels[index] = match >= 0 ? devices[match].Name : empty;
    }

    private async Task SelectAudioDeviceAsync(int index, string? id)
    {
        if (string.Equals(deviceSelections[index], id, StringComparison.OrdinalIgnoreCase)) return;
        if (index == 0) app.SelectedEndpointId = id;
        if (index == 1)
        {
            app.SelectedMicEndpointId = id;
            app.NotifyManualMicSelection(id);
        }
        if (index == 3) app.SelectedPcMicEndpointId = id;
        deviceSelections[index] = id;
        lockedDeviceLabels[index] = (mix[index].Device?.SelectedItem as TextBlock)?.Text;
        await RunUiAsync(() => index switch
        {
            0 => session.SetOutputEndpointAsync(id), 1 => session.SetVirtualMicEndpointAsync(id), _ => SetCaptureDevice(id)
        }, "暂时无法切换音频设备");
    }

    private Task SetCaptureDevice(string? id) { session.SetPcMicEndpoint(id); return Task.CompletedTask; }

    private void SwitchOutputToDefault()
    {
        if (closing) return;
        app.SelectedEndpointId = null;
        _ = RunUiAsync(async () =>
        {
            await session.SwitchS1ToSystemDefaultAsync();
            if (!closing) await RefreshAudioDevicesAsync();
        }, "暂时无法切换输出设备");
    }
}

internal sealed class StereoMeter : StackPanel
{
    private readonly Border[,] cells = new Border[2, 12];
    private readonly int[] peaks = new int[2];
    private readonly long[] updated = new long[2];
    private readonly double[] shown = new double[2];
    private long lastFrame;
    private readonly Brush accent, critical, track;

    internal StereoMeter(Brush accent, Brush critical, Brush track)
    {
        this.accent = accent;
        this.critical = critical;
        this.track = track;
        Spacing = 4;
        VerticalAlignment = VerticalAlignment.Center;
        for (int lane = 0; lane < 2; lane++)
        {
            var row = new Grid { ColumnSpacing = 3 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(14) });
            var label = new TextBlock { Text = lane == 0 ? "L" : "R", FontSize = 9 };
            row.Children.Add(label);
            for (int i = 0; i < 12; i++)
            {
                row.ColumnDefinitions.Add(new());
                var cell = cells[lane, i] = new Border { Background = track, Height = 5, CornerRadius = new CornerRadius(2), Opacity = .45 };
                Grid.SetColumn(cell, i + 1);
                row.Children.Add(cell);
            }
            Children.Add(row);
        }
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }

    internal void Draw((float Left, float Right) levels, long timestamp, bool reduced)
    {
        double dt = lastFrame == 0 ? .033 : Stopwatch.GetElapsedTime(lastFrame, timestamp).TotalSeconds;
        lastFrame = timestamp;
        for (int lane = 0; lane < 2; lane++)
        {
            float level = lane == 0 ? levels.Left : levels.Right;
            double db = level > 0 ? 20 * Math.Log10(level) : -60;
            bool clipping = db > -1;
            double target = clipping ? 12 : Math.Clamp((db + 54) / 54 * 11, 0, 11);
            double segments = shown[lane] = MainWindow.FollowLevel(shown[lane], target, dt, reduced);
            int count = (int)Math.Ceiling(target);
            if (count >= peaks[lane] || reduced || Stopwatch.GetElapsedTime(updated[lane], timestamp).TotalSeconds >= 1.2)
            {
                peaks[lane] = count;
                updated[lane] = timestamp;
            }
            for (int i = 0; i < 12; i++)
            {
                double lit = reduced ? (i < count ? 1 : 0) : Math.Clamp(segments - i, 0, 1);
                bool peak = i == peaks[lane] - 1 && lit < .05;
                var cell = cells[lane, i];
                var brush = i == 11 && (lit > .02 || peak) ? critical : lit > .02 || peak ? accent : track;
                if (!ReferenceEquals(cell.Background, brush)) cell.Background = brush;
                cell.Opacity = peak ? .55 : .45 + .55 * lit;
            }
        }
    }

    internal void Reset()
    {
        Array.Clear(peaks);
        Array.Clear(updated);
        Array.Clear(shown);
        lastFrame = 0;
        foreach (var cell in cells) { cell.Background = track; cell.Opacity = .45; }
    }
}
