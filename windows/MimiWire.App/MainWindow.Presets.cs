using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using MimiWire.Core.Config;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    internal static readonly (string Id, string Name, int Latency)[] Presets =
    [
        ("balanced", "均衡", 35), ("ultra_low_latency", "超低延迟", 20), ("hi_fi", "高保真", 50),
        ("uncompressed_pcm", "PCM", 18), ("bt_stable", "蓝牙抗卡顿", 170)
    ];
    private Grid? presetDetails;
    private Border[] detailCards = [];
    private readonly Button[] presetButtons = new Button[5];
    private readonly FontIcon[] presetChecks = new FontIcon[5];
    private readonly TextBlock[] presetKpi = new TextBlock[2], showValues = new TextBlock[10];
    private readonly Border[] resilienceSegments = new Border[5];
    private readonly FrameworkElement[] profileEditors = new FrameworkElement[10];
    private readonly Control[] profileInputs = new Control[10];
    private readonly TextBlock?[] editorValues = new TextBlock?[10];
    private ToggleSwitch customSwitch = null!;
    private Grid resilienceMeter = null!;
    private TextBlock presetNotice = null!;
    private string? selectedPresetId;
    private bool applyingProfile;
    private string lastPresetKey = "";
    private string previousPreset = "balanced";

    private FrameworkElement BuildPresets()
    {
        var pageBody = new StackPanel { Spacing = 16 };
        customSwitch = Switch("自定义高级参数");
        var customAction = Actions(Label("自定义高级参数", 13), customSwitch);
        customAction.VerticalAlignment = VerticalAlignment.Center;
        customSwitch.Toggled += async (_, _) =>
        {
            if (closing || applyingProfile) return;
            var settings = app.Settings.GetState().Settings;
            if (customSwitch.IsOn) previousPreset = settings.ActivePreset;
            await CommitAsync(new(ActivePreset: customSwitch.IsOn ? "custom" : previousPreset));
            if (!closing) SyncPresetSelection();
        };
        pageBody.Children.Add(Split(Label("音质与预设", 28, true), customAction));
        var row = Columns(5, 10);
        for (int i = 0; i < Presets.Length; i++)
        {
            var preset = Presets[i];
            var name = Label(preset.Name, 14, true);
            name.TextWrapping = TextWrapping.Wrap;
            name.Foreground = Brush("TextFillColorPrimaryBrush");
            var delay = Numeric($"≈ {preset.Latency} ms", 12);
            delay.Foreground = Brush("TextFillColorSecondaryBrush");
            var check = presetChecks[i] = Glyph("\uE73E", 13);
            check.Foreground = accent;
            check.VerticalAlignment = VerticalAlignment.Top;
            check.Visibility = Visibility.Collapsed;
            var button = presetButtons[i] = WithCorners(new Button
            {
                MinHeight = 80, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinWidth = 0, Padding = new Thickness(10),
                Content = new StackPanel { Spacing = 4, Children = { Split(name, check, 4), delay } }
            }, 8);
            AutomationProperties.SetName(button, $"{preset.Name}，约 {preset.Latency} 毫秒");
            button.Click += async (_, _) =>
            {
                if (closing || applyingProfile) return;
                previousPreset = preset.Id;
                var task = app.SelectPresetAsync(preset.Id, app.Settings.GetState().Revision);
                SyncPresetSelection();
                var result = await task;
                if (!closing && result.Revision >= app.Settings.GetState().Revision && !result.AppliedLocally)
                    ShowFeedback(!result.Saved ? "预设未保存" : "预设已保存，暂未应用到本机", InfoBarSeverity.Warning);
            };
            Place(row, button, i);
        }
        pageBody.Children.Add(row);
        var kpi = Columns(3, 10);
        string[] labels = ["音频延迟", "带宽"];
        for (int i = 0; i < labels.Length; i++)
            Place(kpi, Kpi(labels[i], out presetKpi[i]), i);
        resilienceMeter = Columns(5, 4);
        resilienceMeter.Height = 8;
        resilienceMeter.MaxWidth = 170;
        resilienceMeter.Margin = new Thickness(0, 6, 0, 0);
        resilienceMeter.HorizontalAlignment = HorizontalAlignment.Stretch;
        for (int i = 0; i < resilienceSegments.Length; i++)
            Place(resilienceMeter, resilienceSegments[i] = new Border { CornerRadius = new CornerRadius(4) }, i);
        Place(kpi, Kpi("抗丢包", resilienceMeter), 2);
        pageBody.Children.Add(kpi);
        presetDetails = Columns(2, 12);
        presetDetails.RowSpacing = 12;
        presetDetails.RowDefinitions.Add(new() { Height = GridLength.Auto });
        presetDetails.RowDefinitions.Add(new() { Height = GridLength.Auto });
        detailCards = [BuildProfileCard("编码", 0), BuildProfileCard("缓冲与增益", 5)];
        Place(presetDetails, detailCards[0]);
        Place(presetDetails, detailCards[1], 1);
        pageBody.Children.Add(presetDetails);
        presetNotice = Secondary("");
        presetNotice.Visibility = Visibility.Collapsed;
        pageBody.Children.Add(presetNotice);
        return pageBody;
    }

    private void LayoutPresets(double width)
    {
        if (presetDetails is null) return;
        bool narrow = width < 840;
        presetDetails.ColumnSpacing = narrow ? 0 : 12;
        presetDetails.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(detailCards[1], narrow ? 0 : 1);
        Grid.SetRow(detailCards[1], narrow ? 1 : 0);
    }

    private Border BuildProfileCard(string title, int offset)
    {
        string[] labels = ["编码格式", "Opus 模式", "帧时长", "比特率", "冗余级别", "缓冲模式", "目标缓冲", "最大缓冲", "软件增益", "防削波限幅"];
        var panel = new StackPanel();
        var heading = Label(title, 16, true);
        heading.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(heading);
        for (int i = offset; i < offset + 5; i++)
        {
            var label = Label(labels[i], 13);
            var right = new Grid { Width = i is 3 or 6 or 7 or 8 ? 180 : 110, VerticalAlignment = VerticalAlignment.Center };
            var value = showValues[i] = Numeric("");
            value.Foreground = Brush("TextFillColorSecondaryBrush");
            value.TextAlignment = TextAlignment.Right;
            right.Children.Add(value);
            var editor = profileEditors[i] = BuildProfileEditor(i, labels[i]);
            editor.Visibility = Visibility.Collapsed;
            right.Children.Add(editor);
            var row = Split(label, right);
            row.Height = 36;
            if (i != offset)
            {
                var rule = new Border { BorderBrush = Brush("CardStrokeColorDefaultBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Child = row };
                panel.Children.Add(rule);
            }
            else panel.Children.Add(row);
        }
        return Card(panel);
    }

    private FrameworkElement BuildProfileEditor(int index, string label)
    {
        if (index == 9)
        {
            var toggle = Switch(label);
            toggle.HorizontalAlignment = HorizontalAlignment.Right;
            profileInputs[index] = toggle;
            toggle.Toggled += (_, _) => EditProfile(new(LimiterEnabled: toggle.IsOn));
            return toggle;
        }
        if (index is 3 or 6 or 7 or 8)
        {
            var (min, max, unit) = index switch { 3 => (32, 510, " kbps"), 6 => (1, 4000, " ms"), 7 => (1, 4000, " ms"), _ => (-12, 12, " dB") };
            var slider = WithNativeAccent(new Slider { Minimum = min, Maximum = max, StepFrequency = 1,
                VerticalAlignment = VerticalAlignment.Center }, "Slider");
            AutomationProperties.SetName(slider, label);
            var value = editorValues[index] = Numeric("", 12);
            value.MinWidth = 56;
            value.TextAlignment = TextAlignment.Right;
            profileInputs[index] = slider;
            slider.ValueChanged += (_, args) =>
            {
                int next = (int)args.NewValue;
                value.Text = $"{next}{unit}";
                EditProfile(index switch { 3 => new(BitrateKbps: next), 6 => new(TargetBufMs: next), 7 => new(MaxBufMs: next), _ => new(GainDb: next) });
            };
            return Split(slider, value);
        }
        string[] options = index switch { 0 => ["Opus", "PCM"], 1 => ["音乐通用", "快速响应"], 2 => ["5 ms", "10 ms", "20 ms"],
            4 => ["0", "1", "2"], _ => ["自适应", "固定"] };
        var combo = Combo(options, label);
        profileInputs[index] = combo;
        combo.SelectionChanged += (_, _) =>
        {
            int selected = combo.SelectedIndex;
            if (selected < 0) return;
            EditProfile(index switch
            {
                0 => new(Codec: selected == 0 ? "opus" : "pcm16"), 1 => new(OpusApp: selected == 0 ? "audio" : "restricted_lowdelay"),
                2 => new(FrameMs: new[] { 5, 10, 20 }[selected]), 4 => new(RedDepthUdp: selected), _ => new(BufferMode: selected == 0 ? "adaptive" : "fixed")
            });
        };
        return combo;
    }

    private void EditProfile(CustomAudioProfilePatch patch)
    {
        if (closing || applyingProfile || app.Settings.GetState().Settings.ActivePreset != "custom") return;
        var settings = app.Settings.GetState().Settings;
        var proposed = patch.Apply(settings.Custom);
        if (proposed.TargetBufMs > proposed.MaxBufMs)
        {
            ShowFeedback("目标缓冲不能超过最大缓冲", InfoBarSeverity.Warning);
            return;
        }
        _ = CommitAsync(new(Custom: patch), debounce: true);
    }

    internal void SyncPresetSelection()
    {
        if (closing || presetDetails is null) return;
        var state = app.Settings.GetState();
        var s = session.GetSnapshot();
        bool bt = App.IsBluetoothConnected(session.GetTrayState());
        string key = $"{state.Settings.ActivePreset}|{s.TransportKind}|{bt}";
        if (lastPresetKey == key) { UpdatePresetStatus(s); return; }
        lastPresetKey = key;
        var settings = state.Settings;
        selectedPresetId = settings.ActivePreset;
        bool custom = settings.ActivePreset == "custom";
        applyingProfile = true;
        try
        {
            customSwitch.IsOn = custom;
            for (int i = 0; i < Presets.Length; i++)
            {
                var button = presetButtons[i];
                button.IsEnabled = !bt || Presets[i].Id != "uncompressed_pcm";
                ToolTipService.SetToolTip(button, button.IsEnabled ? null : "蓝牙连接期间使用蓝牙抗卡顿");
            }
            UpdatePresetCardColors();
            var profile = settings.Custom;
            if (AudioPresets.All.TryGetValue(settings.ActivePreset, out var selectedPreset))
            {
                var transport = s.TransportKind ?? TransportKind.UsbAdb;
                var resolved = AudioPresets.ResolveForTransport(settings, transport);
                profile = new(resolved.Codec, resolved.Mode == "lowdelay" ? "restricted_lowdelay" : "audio", resolved.FrameMs,
                    resolved.BitrateKbps, resolved.RedDepth, selectedPreset.BufferMode, selectedPreset.TargetBufMs, selectedPreset.MaxBufMs);
            }
            for (int i = 0; i < showValues.Length; i++)
            {
                showValues[i].Visibility = Show(!custom);
                profileEditors[i].Visibility = Show(custom);
            }
            string[] values = [profile.Codec == "opus" ? "Opus" : "PCM", profile.OpusApp == "audio" ? "音乐通用" : "快速响应",
                $"{profile.FrameMs} ms", $"{profile.BitrateKbps} kbps", $"{profile.RedDepthUdp}", profile.BufferMode == "adaptive" ? "自适应" : "固定",
                $"{profile.TargetBufMs} ms", $"{profile.MaxBufMs} ms", $"{profile.GainDb:0.#} dB", profile.LimiterEnabled ? "开启" : "关闭"];
            for (int i = 0; i < values.Length; i++)
            {
                showValues[i].Text = values[i];
                if (editorValues[i] is { } text) text.Text = values[i];
            }
            if (custom)
            {
                ((ComboBox)profileInputs[0]).SelectedIndex = profile.Codec == "opus" ? 0 : 1;
                ((ComboBox)profileInputs[1]).SelectedIndex = profile.OpusApp == "audio" ? 0 : 1;
                ((ComboBox)profileInputs[2]).SelectedIndex = profile.FrameMs switch { 5 => 0, 10 => 1, _ => 2 };
                ((Slider)profileInputs[3]).Value = profile.BitrateKbps;
                ((ComboBox)profileInputs[4]).SelectedIndex = profile.RedDepthUdp;
                ((ComboBox)profileInputs[5]).SelectedIndex = profile.BufferMode == "adaptive" ? 0 : 1;
                ((Slider)profileInputs[6]).Value = profile.TargetBufMs;
                ((Slider)profileInputs[7]).Value = profile.MaxBufMs;
                ((Slider)profileInputs[8]).Value = profile.GainDb;
                ((ToggleSwitch)profileInputs[9]).IsOn = profile.LimiterEnabled;
            }
        }
        finally { applyingProfile = false; }
        UpdatePresetStatus(s);
    }

    private void UpdatePresetStatus(SessionSnapshot s)
    {
        if (presetDetails is null) return;
        var settings = app.Settings.GetState().Settings;
        var preset = Presets.FirstOrDefault(p => p.Id == settings.ActivePreset);
        bool bt = App.IsBluetoothConnected(session.GetTrayState());
        bool fallback = bt && (settings.ActivePreset == "uncompressed_pcm" || (settings.ActivePreset == "custom" && settings.Custom.Codec == "pcm16"));
        var resolved = AudioPresets.ResolveForTransport(settings, s.TransportKind ?? TransportKind.UsbAdb);
        var selectedDelay = preset.Latency == 0 ? settings.Custom.TargetBufMs : preset.Latency;
        double? estimate = ReceiveBuffer(s) is { } buffer && s.RttMs is double rtt ? buffer.Actual + rtt : null;
        presetKpi[0].Text = $"≈ {estimate ?? (fallback ? 170 : selectedDelay):0} ms";
        AudioStreamConfig?[] configs = [s.PhoneMediaConfig, s.PhoneMicConfig, s.PcAudioConfig, s.PcMicConfig];
        var rates = configs.OfType<AudioStreamConfig>().Select(c => c.BitrateKbps).Distinct().ToArray();
        presetKpi[1].Text = rates.Length > 1 ? "多种码率" : $"{rates.FirstOrDefault(resolved.BitrateKbps)} kbps";
        int resilience = bt ? 5 : Math.Min(5, 1 + resolved.RedDepth + (selectedDelay / 30));
        for (int i = 0; i < resilienceSegments.Length; i++)
            resilienceSegments[i].Background = i < resilience ? accent : highContrast ? Brush("ControlStrokeColorDefaultBrush") : neutralTint;
        AutomationProperties.SetName(resilienceMeter, $"抗丢包 {resilience} / 5");
        RemoteConfigConfirmation[] confirm = [s.S1ConfigConfirmation, s.S3ConfigConfirmation, default, default];
        var notices = new List<string>();
        if (fallback) notices.Add("蓝牙连接使用「蓝牙抗卡顿」");
        for (int i = 0; i < configs.Length; i++)
        {
            if (configs[i] is not { } cfg) continue;
            string status = confirm[i] switch
            {
                RemoteConfigConfirmation.Pending => "（等待手机确认）",
                RemoteConfigConfirmation.Rejected => "（手机未接受更改）",
                _ => ""
            };
            string codec = cfg.Codec == "pcm16" ? "PCM16" : cfg.Mode == "lowdelay" ? "Opus 低延迟" : "Opus";
            notices.Add($"{StreamNames[i]} · {codec} · {cfg.FrameMs} ms · {cfg.BitrateKbps} kbps · RED {cfg.RedDepth}{status}");
        }
        string notice = string.Join(Environment.NewLine, notices);
        if (presetNotice.Text != notice)
        {
            presetNotice.Text = notice;
            presetNotice.Visibility = Show(notice.Length > 0);
            ToolTipService.SetToolTip(presetNotice, notice.Length > 0 ? notice : null);
        }
    }

    private void UpdatePresetCardColors()
    {
        if (presetDetails is null || selectedPresetId is null) return;
        for (int i = 0; i < presetButtons.Length; i++)
        {
            var button = presetButtons[i];
            bool selected = selectedPresetId == Presets[i].Id;
            button.Background = selected && !highContrast ? accentTint : Brush("CardBackgroundFillColorDefaultBrush");
            button.BorderBrush = selected ? accent : Brush("CardStrokeColorDefaultBrush");
            button.BorderThickness = new Thickness(selected ? 1.5 : 1);
            presetChecks[i].Visibility = Show(selected);
            AutomationProperties.SetItemStatus(button, selected ? "已选中" : "");
        }
    }
}
