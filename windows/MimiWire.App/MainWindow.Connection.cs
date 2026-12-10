using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.App;

internal sealed record ConnectionTarget(TransportKind Kind, string Name, string Address, int Port = 49160, bool RouteWarning = false);

public sealed partial class MainWindow
{
    private static readonly TransportKind[] Channels = [TransportKind.UsbAdb, TransportKind.LanUdp, TransportKind.BtRfcomm, TransportKind.UsbRndis];
    private static readonly string[] ChannelIcons = ["\uE88E", "\uE701", "\uE702", "\uE839"];
    private readonly ToggleButton[] segments = new ToggleButton[4];
    private ComboBox targetPicker = null!;
    private Button connectButton = null!, refreshButton = null!, manualButton = null!;
    private TextBlock pickerHint = null!;
    private ProgressRing pickerBusy = null!;
    private Flyout? switchFlyout, manualFlyout;
    private MenuFlyout? overflow;
    private ConnectionTarget? selectedTarget;
    private ConnectionTarget? reconnectTarget => app.ReconnectTarget;
    private ConnectionTarget? activeTarget => app.ActiveTarget;
    private IReadOnlyList<ConnectionTarget> targets = [];
    private readonly Dictionary<TransportKind, ConnectionTarget> manualTargets = [];
    private int transportIndex, discoveryGeneration;
    private bool updatingPicker;
    private bool connecting => app.ConnectionOperation is not null;
    private ConnectionFailure? connectionFailure;
    private CancellationTokenSource? discovery;
    private TransportKind SelectedChannel => Channels[transportIndex];

    private FrameworkElement BuildConnectionPicker()
    {
        transportIndex = Math.Clamp(app.SelectedTransportIndex, 0, 3);
        var pane = new StackPanel { Spacing = 6, MaxWidth = 440, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
        var options = Columns(4, 3);
        for (int i = 0; i < segments.Length; i++)
        {
            int index = i;
            var label = Label(Channel(Channels[i]), 12);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            var glyph = Glyph(ChannelIcons[i], 20);
            var button = segments[i] = new ToggleButton
            {
                Height = 56, MinWidth = 0, Padding = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 3, Children = { glyph, label } }
            };
            button.Resources["ToggleButtonBackgroundChecked"] = accentTint;
            button.Resources["ToggleButtonBackgroundCheckedPointerOver"] = accentSoftHover;
            button.Resources["ToggleButtonBackgroundCheckedPressed"] = accentSoftPressed;
            foreach (string state in new[] { "Checked", "CheckedPointerOver", "CheckedPressed" })
            {
                button.Resources["ToggleButtonForeground" + state] = accent;
                button.Resources["ToggleButtonBorderBrush" + state] = accent;
            }
            AutomationProperties.SetName(button, label.Text);
            button.Click += (_, _) =>
            {
                transportIndex = app.SelectedTransportIndex = index;
                selectedTarget = null;
                UpdateSegments();
                _ = DiscoverAsync();
            };
            Place(options, button, i);
        }
        pane.Children.Add(options);
        targetPicker = Combo([], "选择设备");
        targetPicker.PlaceholderText = "选择设备";
        targetPicker.DropDownOpened += (_, _) =>
        {
            if (targets.Count == 0 && discovery is null) _ = DiscoverAsync();
        };
        targetPicker.SelectionChanged += (_, _) =>
        {
            if (updatingPicker) return;
            selectedTarget = targetPicker.SelectedIndex < 0 ? null : targets[targetPicker.SelectedIndex];
            connectButton.IsEnabled = selectedTarget is not null;
            UpdateWarning(snapshot);
        };
        connectButton = Primary("连接", () =>
        {
            if (selectedTarget is { } target) _ = ConnectTargetAsync(target, false);
        });
        connectButton.IsEnabled = false;
        refreshButton = Button(Glyph("\uE72C"), () => _ = DiscoverAsync());
        ToolTipService.SetToolTip(refreshButton, "查找设备");
        AutomationProperties.SetName(refreshButton, "查找设备");
        manualButton = Button(Glyph("\uE70F"), ShowManualEntry);
        ToolTipService.SetToolTip(manualButton, "手动输入");
        AutomationProperties.SetName(manualButton, "手动输入");
        var pair = Button(Glyph("\uED14"), () => _ = ShowQrAsync());
        ToolTipService.SetToolTip(pair, "扫码配对");
        AutomationProperties.SetName(pair, "扫码配对");
        pane.Children.Add(Split(targetPicker, Actions(connectButton, refreshButton, manualButton, pair), 4));
        pickerHint = Secondary("");
        pickerBusy = WithNativeAccent(new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed }, "ProgressRing");
        var help = Actions(pickerBusy, pickerHint);
        pane.Children.Add(help);
        UpdateSegments();
        return pane;
    }

    private void UpdateSegments()
    {
        for (int i = 0; i < segments.Length; i++)
        {
            var button = segments[i];
            bool current = i == transportIndex;
            if (button.Content is StackPanel content)
            {
                Brush foreground = current ? accent : Brush("TextFillColorPrimaryBrush");
                ((FontIcon)content.Children[0]).Foreground = foreground;
                ((TextBlock)content.Children[1]).Foreground = foreground;
            }
            button.IsChecked = current;
            button.BorderThickness = new Thickness(current ? 1.5 : 1);
            button.BorderBrush = current ? accent : null;
            button.Background = current && !highContrast ? accentTint : null;
        }
        manualButton.Visibility = Show(SelectedChannel != TransportKind.UsbAdb);
    }

    private bool CheckSelectedChannelStyle()
    {
        var button = segments[transportIndex];
        return button.IsChecked == true && VisualTreeHelper.GetChildrenCount(button) == 1 &&
            VisualTreeHelper.GetChild(button, 0) is ContentPresenter
            {
                Background: SolidColorBrush background, BorderBrush: SolidColorBrush border,
                Foreground: SolidColorBrush foreground, BorderThickness.Left: 1.5
            } && background.Color.A is 41 or 55 or 68 && border.Color == accent.Color && foreground.Color == accent.Color;
    }

    private async Task DiscoverAsync()
    {
        if (closing || !visible || page != "home" || Live(snapshot) || connecting) return;
        discovery?.Cancel();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        discovery = operation;
        int generation = ++discoveryGeneration;
        var kind = SelectedChannel;
        pickerBusy.IsActive = true;
        pickerBusy.Visibility = Visibility.Visible;
        pickerHint.Text = "正在查找设备…";
        connectButton.IsEnabled = false;
        try
        {
            var found = await FindTargetsAsync(kind, operation.Token);
            if (closing || generation != discoveryGeneration || page != "home") return;
            SetTargets(kind, found);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!closing && generation == discoveryGeneration) SetTargets(kind, []);
        }
        finally
        {
            if (ReferenceEquals(discovery, operation)) discovery = null;
            if (!closing && generation == discoveryGeneration)
            {
                pickerBusy.IsActive = false;
                pickerBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task<IReadOnlyList<ConnectionTarget>> FindTargetsAsync(TransportKind kind, CancellationToken token)
    {
        switch (kind)
        {
            case TransportKind.UsbAdb:
                return (await session.ListAdbDevicesAsync(token)).Where(d => d.IsConnected)
                    .Select(d => new ConnectionTarget(kind, d.DisplayName, d.Serial)).ToArray();
            case TransportKind.LanUdp:
                return NetworkTargets(kind, await session.DiscoverLanAsync(token));
            case TransportKind.BtRfcomm:
                return (await session.ListBluetoothDevicesAsync(token)).Where(d => d.Authenticated)
                    .Select(d => new ConnectionTarget(kind, d.Name, d.Address, 0)).ToArray();
            default:
                var gateways = (await session.DetectRndisAsync(token)).Where(d => d.PhoneGatewayIp is not null)
                    .ToLookup(d => d.PhoneGatewayIp!, StringComparer.Ordinal);
                var announced = (await session.DiscoverRndisAsync(gateways.Select(g => g.Key), token)).ToLookup(d => d.Host);
                var devices = gateways.SelectMany(g => announced.Contains(g.Key)
                    ? announced[g.Key] : [session.DescribeRndisGateway(g.Key)]).ToArray();
                return NetworkTargets(kind, devices, host => gateways[host].Any(d => d.MayHijackDefaultRoute));
        }
    }

    private static ConnectionTarget[] NetworkTargets(TransportKind kind, IReadOnlyList<DiscoveredDevice> devices,
        Func<string, bool>? routeWarning = null) =>
        devices.Select(d => new ConnectionTarget(kind, d.DeviceName, d.Host, d.TcpPort,
            routeWarning?.Invoke(d.Host) == true)).ToArray();

    private void SetTargets(TransportKind kind, IReadOnlyList<ConnectionTarget> found)
    {
        if (manualTargets.TryGetValue(kind, out var manual) && !found.Any(t => t.Address == manual.Address && t.Port == manual.Port))
            found = [..found, manual];
        var previous = selectedTarget;
        targets = found;
        updatingPicker = true;
        try
        {
            targetPicker.ItemsSource = found.Select(TargetItem).ToArray();
            int match = found.ToList().FindIndex(t => t.Address == previous?.Address && t.Port == previous.Port);
            targetPicker.SelectedIndex = match >= 0 ? match : found.Count == 1 ? 0 : -1;
        }
        finally { updatingPicker = false; }
        selectedTarget = targetPicker.SelectedIndex < 0 ? null : targets[targetPicker.SelectedIndex];
        connectButton.IsEnabled = selectedTarget is not null;
        pickerHint.Text = found.Count == 0 ? ChannelHelp(kind) : "";
        UpdateWarning(snapshot);
    }

    private static TextBlock TargetItem(ConnectionTarget target)
    {
        var label = Label(target.Name, 13);
        ToolTipService.SetToolTip(label, target.Port == 0 ? target.Address : $"{target.Address} · {target.Port}");
        return label;
    }

    private static string ChannelHelp(TransportKind kind) => kind switch
    {
        TransportKind.UsbAdb => "请用 USB 连接手机并允许 USB 调试",
        TransportKind.LanUdp => "请将手机和电脑接入同一局域网",
        TransportKind.BtRfcomm => "请先在 Windows 蓝牙设置中配对",
        _ => "请连接 USB 线并开启手机的 USB 共享"
    };

    private void ShowManualEntry()
    {
        var kind = SelectedChannel;
        manualFlyout = BuildManualEntry(kind, manual =>
        {
            manualTargets[kind] = manual;
            selectedTarget = manual;
            SetTargets(kind, targets);
        });
        manualFlyout.ShowAt(manualButton);
    }

    private Flyout BuildManualEntry(TransportKind kind, Action<ConnectionTarget> selected)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 220 };
        var address = WithNativeAccent(new TextBox { Header = kind == TransportKind.BtRfcomm ? "蓝牙地址" : "手机地址" }, "TextControl");
        var port = WithNativeAccent(new TextBox { Header = "端口", Text = "49160", Visibility = Show(kind != TransportKind.BtRfcomm) }, "TextControl");
        var hint = Secondary("");
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Bottom };
        panel.Children.Add(address);
        panel.Children.Add(port);
        panel.Children.Add(hint);
        panel.Children.Add(Button("使用此地址", () =>
        {
            int number = 0;
            string host = address.Text.Trim();
            if (host.Length == 0 || kind != TransportKind.BtRfcomm &&
                (Uri.CheckHostName(host) == UriHostNameType.Unknown || !int.TryParse(port.Text, out number) || number is < 1 or > 65535))
            {
                hint.Text = "请检查地址和端口";
                return;
            }
            flyout.Hide();
            selected(new(kind, "手动输入的手机", host, number));
        }));
        return flyout;
    }

    private void ShowSwitchFlyout()
    {
        if (closing || connecting) return;
        var panel = new StackPanel { Spacing = 6, Width = 264 };
        var heading = Label("切换通道", 15, true);
        panel.Children.Add(heading);
        var optionGroup = new StackPanel { Spacing = 2 };
        panel.Children.Add(optionGroup);
        var devices = Combo([], "切换目标");
        devices.PlaceholderText = "选择设备";
        var warning = Secondary("");
        warning.TextWrapping = TextWrapping.Wrap;
        var probeRing = WithNativeAccent(new ProgressRing { Width = 14, Height = 14, Visibility = Visibility.Collapsed }, "ProgressRing");
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        switchFlyout = flyout;
        var probe = new FlyoutProbe();
        IReadOnlyList<ConnectionTarget> found = [];
        var next = snapshot.TransportKind;
        RadioButton? currentRadio = null;
        bool restoringSelection = false;
        var go = Primary("切换", () => { });
        go.IsEnabled = false;
        go.Click += async (_, _) =>
        {
            if (devices.SelectedIndex < 0 || connecting) return;
            var target = found[devices.SelectedIndex];
            warning.Text = "切换中…";
            probeRing.Visibility = Visibility.Visible;
            probeRing.IsActive = true;
            devices.IsEnabled = false;
            optionGroup.IsHitTestVisible = false;
            go.IsEnabled = false;
            await ConnectTargetAsync(target, true);
            if (closing || !ReferenceEquals(switchFlyout, flyout)) return;
            if (connectionFailure is null || !Live(session.GetSnapshot())) flyout.Hide();
            else
            {
                restoringSelection = true;
                if (currentRadio is not null) currentRadio.IsChecked = true;
                restoringSelection = false;
                next = snapshot.TransportKind;
                devices.ItemsSource = null;
                warning.Text = connectionFailure.Message;
                probeRing.IsActive = false;
                probeRing.Visibility = Visibility.Collapsed;
                devices.IsEnabled = true;
                optionGroup.IsHitTestVisible = true;
                go.IsEnabled = false;
                currentRadio?.Focus(FocusState.Programmatic);
            }
        };
        devices.SelectionChanged += (_, _) => go.IsEnabled = devices.SelectedIndex >= 0 && !connecting;
        for (int i = 0; i < Channels.Length; i++)
        {
            var kind = Channels[i];
            bool active = snapshot.TransportKind == kind;
            var label = active && snapshot.RttMs is double rtt ? $"{rtt:0} ms" : "未测";
            var radio = new RadioButton { GroupName = "switch-channel", IsChecked = active, MinHeight = 32,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Split(Label(Channel(kind)), Numeric(label, 12)) };
            WithNativeAccent(radio, "RadioButton");
            if (active) currentRadio = radio;
            radio.Checked += async (_, _) =>
            {
                if (closing || connecting || restoringSelection || !ReferenceEquals(switchFlyout, flyout)) return;
                next = kind;
                using var request = probe.Start(lifetime.Token);
                found = [];
                devices.ItemsSource = null;
                go.IsEnabled = false;
                if (active) { warning.Text = ""; probeRing.IsActive = false; probeRing.Visibility = Visibility.Collapsed; probe.Clear(request); return; }
                warning.Text = "正在查找设备…";
                probeRing.IsActive = true;
                probeRing.Visibility = Visibility.Visible;
                try
                {
                    var result = await FindTargetsAsync(kind, request.Token);
                    if (closing || !probe.IsCurrent(request)) return;
                    found = result;
                    devices.ItemsSource = found.Select(TargetItem).ToArray();
                    devices.SelectedIndex = found.Count == 1 ? 0 : -1;
                    warning.Text = found.Count > 0 ? "" : ChannelHelp(kind);
                }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    if (!closing && probe.IsCurrent(request)) warning.Text = ChannelHelp(kind);
                }
                finally
                {
                    if (probe.Clear(request) && !closing)
                    {
                        probeRing.IsActive = false;
                        probeRing.Visibility = Visibility.Collapsed;
                    }
                }
            };
            optionGroup.Children.Add(radio);
        }
        var manual = Button("手动输入", () =>
        {
            if (next is not { } kind || kind == TransportKind.UsbAdb || kind == snapshot.TransportKind || connecting) return;
            flyout.Hide();
            manualFlyout = BuildManualEntry(kind, target => _ = ConnectTargetAsync(target, true));
            manualFlyout.ShowAt(switchButton);
        });
        panel.Children.Add(devices);
        panel.Children.Add(Actions(probeRing, warning));
        panel.Children.Add(Actions(go, manual));
        flyout.Closed += (_, _) =>
        {
            probe.Cancel();
            if (ReferenceEquals(switchFlyout, flyout)) switchFlyout = null;
        };
        flyout.ShowAt(switchButton);
    }

    private async Task ConnectTargetAsync(ConnectionTarget target, bool switching, Guid? offer = null, CancellationToken qrToken = default)
    {
        if (closing || connecting) return;
        connectionFailure = null;
        homeConnectionError.IsOpen = false;
        homeConnectionError.ActionButton = null;
        var requested = app.ConnectAsync(target, switching, offer, qrToken);
        UpdateHome(session.GetSnapshot());
        try
        {
            var failure = await requested.WaitAsync(lifetime.Token);
            if (closing) return;
            connectionFailure = failure;
            if (failure is null) return;
            homeConnectionError.Title = failure.Message;
            homeConnectionError.ActionButton = failure.PairAgain ? Button("扫码配对", () => _ = ShowQrAsync()) : null;
            homeConnectionError.IsOpen = true;
            if (page == "home" && offer is null) homeConnectionError.StartBringIntoView();
        }
        catch (OperationCanceledException) when (closing) { }
        finally { if (!closing) Poll(); }
    }

    private void CancelConnection()
    {
        if (app.ConnectionOperation is { } operation) operation.Cancel();
        else _ = RunUiAsync(session.DisconnectAsync, "暂时无法取消连接");
    }

    private void Rejoin()
    {
        if (reconnectTarget is { } target) _ = ConnectTargetAsync(target, false);
    }

    private void ShowOverflow()
    {
        overflow = new MenuFlyout();
        Add("扫码配对", () => _ = ShowQrAsync());
        Add("后台运行检查", () => _ = ShowHealthAsync());
        Add("停止全部音频", () => _ = RunUiAsync(app.StopAllStreamsAsync, "部分音频暂时无法停止"));
        Add("撤销配对", () =>
        {
            if (session.GetSnapshot().ConnectedDevice is { } device)
                _ = ConfirmRevokeAsync(device.Fingerprint, DeviceName(device.DeviceName));
        });
        Add("断开连接", () => _ = RunUiAsync(session.DisconnectAsync, "暂时无法断开连接"));
        overflow.ShowAt(overflowButton);
        void Add(string text, Action click)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => click();
            overflow.Items.Add(item);
        }
    }

    private async Task ShowHealthAsync()
    {
        var state = session.GetSnapshot();
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(Label(Live(state) ? "手机已连接" : "手机未连接"));
        content.Children.Add(Label(endpointCount > 0 ? "电脑音频设备就绪" : "未找到电脑音频设备"));
        if (state.PcSpeakerRestorePending) content.Children.Add(Label("扬声器恢复待确认"));
        await ShowDialogAsync(new ContentDialog { Title = "后台运行检查", CloseButtonText = "关闭", Content = content });
    }

    private void CloseConnectionFlyouts()
    {
        discovery?.Cancel();
        ++discoveryGeneration;
        switchFlyout?.Hide();
        manualFlyout?.Hide();
        overflow?.Hide();
        switchFlyout = manualFlyout = null;
        overflow = null;
        if (pickerBusy is not null) { pickerBusy.Visibility = Visibility.Collapsed; pickerBusy.IsActive = false; }
    }
}
