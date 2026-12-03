using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MimiWire.Core.Audio;
using MimiWire.Core.Native;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.App;
public sealed partial class MainWindow : Window
{
    private readonly App app;
    private readonly MimiWireClientSession session;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private bool ready, closing, sasOpen, updatingOutputs;
    private int ticks, endpointCount;
    private string? endpointError, selectedEndpointId, activeSasCode;
    private ContentDialog? activeSasDialog;
    private IReadOnlyList<AdbDeviceInfo> adb = [];
    private IReadOnlyList<BluetoothDeviceInfo> btDevices = [];
    private IReadOnlyList<DiscoveredDevice> discovered = [];
    private IReadOnlyList<RenderEndpoint> endpoints = [];
    private string Logs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "logs");
    public MainWindow(App owner)
    {
        app = owner; session = owner.Session;
        InitializeComponent();
        ExtendsContentIntoTitleBar = true; SetTitleBar(TitleBar);
        selectedEndpointId = app.SelectedEndpointId; selectedMicId = app.SelectedMicEndpointId;
        Transport.SelectedIndex = app.SelectedTransportIndex; Host.Text = app.LanHost; Port.Text = app.LanPort;
        RndisHost.Text = app.RndisHost; RndisPort.Text = app.RndisPort; BtAddress.Text = app.BtAddress; MicProcessing.SelectedIndex = app.MicProcessingIndex;
        AutoStart.IsOn = StartupManager.IsEnabled();
        MinimizeToTray.IsOn = app.MinimizeToTray; MinimizeToTray.IsEnabled = app.TrayAvailable;
        var snapshot = session.GetSnapshot(); Mute.IsOn = snapshot.LocalMuted; MicMute.IsOn = snapshot.MicMuted;
        LocalVolume.Value = Math.Clamp(Math.Round(snapshot.LocalVolume * 100), 0, 200);
        LocalVolume.Header = $"手机媒体音量：{(int)Math.Round(LocalVolume.Value)}%";
        MicVolume.Value = Math.Clamp(Math.Round(snapshot.MicVolume * 100), 0, 200);
        MicVolume.Header = $"手机麦克风音量：{(int)Math.Round(MicVolume.Value)}%";
        MutePcSpeakers.IsOn = snapshot.MutePcSpeakersWhenStreaming;
        AbiStatus.Text = "核心库 ABI：接收器已初始化";
        AppWindow.Closing += Window_Closing; Closed += Window_Closed;
        Nav.SelectedItem = Nav.MenuItems[0];
        timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromMilliseconds(1000.0 / 30); timer.Tick += Timer_Tick; timer.Start();
        InitializeProfiles(); ready = true; Root.Loaded += Root_Loaded;
    }
    private async void Root_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshOutputs(); await RefreshMic(); await RefreshPcMic();
        if (App.Smoke)
        {
            await Task.Delay(1200);
            bool passed = Root.IsLoaded && endpointCount > 0 && string.IsNullOrEmpty(endpointError);
            App.WriteSmoke(new { passed, endpointCount, endpointError, uiLoaded = Root.IsLoaded, trayShellAvailable = app.TrayAvailable, trayRegistered = app.TrayRegistered });
            Environment.ExitCode = passed ? 0 : 1; await app.ExitApplicationAsync();
        }
    }
    private void Window_Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs e)
    {
        if (app.Destroying || (!app.Exiting && !App.Smoke && !App.SmokeTrayDestroy && app.TrayAvailable && MinimizeToTray.IsOn)) { PrepareClose(); return; }
        if (!app.Exiting) { e.Cancel = true; _ = app.ExitApplicationAsync(); return; }
        PrepareClose();
    }
    private void PrepareClose()
    {
        if (closing) return;
        try { session.PersistAudioLevels(); } catch (Exception ex) { Message.Text = "保存音频设置失败：" + ex.Message; }
        closing = true; timer.Stop(); timer.Tick -= Timer_Tick; Root.Loaded -= Root_Loaded;
        app.SelectedEndpointId = selectedEndpointId; app.SelectedMicEndpointId = selectedMicId;
        app.SelectedTransportIndex = Transport.SelectedIndex; app.LanHost = Host.Text; app.LanPort = Port.Text;
        app.RndisHost = RndisHost.Text; app.RndisPort = RndisPort.Text; app.BtAddress = BtAddress.Text; app.MicProcessingIndex = MicProcessing.SelectedIndex;
        app.MinimizeToTray = MinimizeToTray.IsOn;
        try { activeSasDialog?.Hide(); } catch (COMException) { } CancelQrDialog();
    }
    private void Window_Closed(object sender, WindowEventArgs args)
    {
        PrepareClose(); AppWindow.Closing -= Window_Closing; Closed -= Window_Closed; app.OnMainWindowClosed(this);
    }
    internal void DestroyToTray() { PrepareClose(); Close(); }
    internal bool IsUiLoaded => Root.IsLoaded;
    private void Timer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        var s = session.GetSnapshot(); UpdatePhase2(s); LeftMeter.Value = Math.Clamp(s.PeakL, 0, 1); RightMeter.Value = Math.Clamp(s.PeakR, 0, 1);
        if (++ticks % 15 != 0) return;
        UpdateRevokeButton(s); UpdateCharts(s);
        StatusText.Text = $"连接：{s.LinkState}    配对：{s.PairingState}    {s.ConnectedDevice?.DeviceName ?? "未连接设备"}    {(s.TransportKind == TransportKind.UsbAdb ? "USB ADB" : s.TransportKind == TransportKind.LanUdp ? "LAN Wi-Fi" : s.TransportKind == TransportKind.UsbRndis ? "USB RNDIS" : s.TransportKind == TransportKind.BtRfcomm ? "蓝牙 RFCOMM" : "—")}";
        ConnectionDetails.Text = $"RTT：{(s.RttMs is double r ? r.ToString("F1") : "—")} ms    缓冲水位：{s.ReceiverStats.ActualBufMs:F1} ms";
        AudioStatus.Text = DescribeAudio(s);
        var x = s.ReceiverStats;
        double total = (double)x.RxPackets + x.PlcFrames;
        double plcPct = total > 0 ? x.PlcFrames * 100.0 / total : 0.0;
        Metrics.Text = $"RTT：{(s.RttMs is double rtt ? rtt.ToString("F1") : "—")} ms\n网络抖动：{x.JitterMs:F1} ms\n目标缓冲 / 实际水位：{x.TargetBufMs:F1} / {x.ActualBufMs:F1} ms\n时钟漂移：{x.DriftPpm:F1} ppm    重采样比：{x.ResampleRatio:F6}\n收包：{x.RxPackets}    晚包 / 丢包：{x.RxLatePackets} / {x.RxLostPackets}\nRED 恢复：{x.RedRecovered}    PLC 帧：{x.PlcFrames}（{plcPct:0.00}%）\n欠载 / 溢出：{x.Underruns} / {x.Overruns}\n认证失败 / 重放拦截：{s.AuthFailures} / {s.ReplaysDropped}";
        var mic = s.MicReceiverStats;
        Metrics.Text += $"\nStream 2：{s.PcSystem} · {s.PcAudioConfig}\nStream 3：{s.PhoneMic} · {s.PhoneMicConfig}\n麦克风收包 / 丢包 / 晚包：{mic.RxPackets} / {mic.RxLostPackets} / {mic.RxLatePackets}\n麦克风缓冲：{mic.ActualBufMs:F1} ms · 抖动：{mic.JitterMs:F1} ms · PLC：{mic.PlcFrames}\n发送过期丢弃：{s.TxDroppedExpired} · 写入阻塞 P99：{s.TxWriteBlockP99Ms:F1} ms";
        if (activeSasDialog is not null && (s.PairingState != PairingState.PairingPending || s.SasCode != activeSasCode))
        {
            try { activeSasDialog.Hide(); } catch (COMException) { }
        }
        if (!sasOpen && !closing && Root.XamlRoot is not null && s.PairingState == PairingState.PairingPending && !string.IsNullOrEmpty(s.SasCode))
            _ = ShowSas(s.SasCode);
    }
    private static string DescribeAudio(SessionSnapshot s)
    {
        string followed = s.OutputEndpointState == OutputEndpointState.FollowingDefault && s.ActiveOutputEndpoint is { } active ? $"（当前默认：{active.FriendlyName} · {active.MixSampleRate / 1000.0:0.##} kHz）" : "";
        if (s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent) followed += "（Root 专业捕获 · 锁屏不断流）";
        if (s.OutputEndpointState == OutputEndpointState.EndpointMissing) return "电脑输出设备已断开，请重新选择" + (s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent ? "（Root 专业捕获 · 锁屏不断流）" : "");
        if (s.PeerCaptureState is PeerCaptureAuthState.AwaitingUserConsent or PeerCaptureAuthState.NotGranted or PeerCaptureAuthState.RevokedBySystem || s.PhoneMedia == StreamFlowState.WaitingAuth) return "等待手机授权" + followed;
        return (s.PhoneMedia switch { StreamFlowState.ActiveSilent => "捕获已启动，当前未检测到声音", StreamFlowState.ActiveAudible => "音频传输中", StreamFlowState.Starting => "正在启动音频捕获", StreamFlowState.ErrorRecoverable => "音频暂时中断，正在恢复", StreamFlowState.ErrorActionRequired => "音频需要操作，请检查手机授权", _ => $"音频未启动 · 手机授权：{s.PeerCaptureState} · 输出：{s.OutputEndpointState}" }) + followed;
    }
    private async Task ShowSas(string code)
    {
        sasOpen = true;
        activeSasCode = code;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "确认配对码",
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "请确认手机上显示相同的六位数字。" },
                        new TextBlock { Text = code.Length == 6 ? code.Insert(3, " ") : code, FontFamily = new FontFamily("Consolas"), FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center }
                    }
                },
                PrimaryButtonText = "确认匹配",
                CloseButtonText = "拒绝",
                DefaultButton = ContentDialogButton.Primary
            };
            activeSasDialog = dialog;
            var result = await dialog.ShowAsync();
            var current = session.GetSnapshot();
            if (!closing && current.PairingState == PairingState.PairingPending && current.SasCode == code)
                session.ConfirmSas(result == ContentDialogResult.Primary);
        }
        catch (COMException) { }
        finally
        {
            activeSasDialog = null;
            activeSasCode = null;
            sasOpen = false;
        }
    }
    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args) { if (HomePage == null) return; var tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString(); HomePage.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed; PresetsPage.Visibility = tag == "presets" ? Visibility.Visible : Visibility.Collapsed; DiagnosticsPage.Visibility = tag == "diagnostics" ? Visibility.Visible : Visibility.Collapsed; SettingsPage.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed; }
    private void Transport_Changed(object sender, SelectionChangedEventArgs e) { if (UsbPanel == null || LanPanel == null || RndisPanel == null || BtPanel == null) return; UsbPanel.Visibility = Transport.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed; LanPanel.Visibility = Transport.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed; RndisPanel.Visibility = Transport.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed; BtPanel.Visibility = Transport.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed; }
    private async void RefreshBt_Click(object sender, RoutedEventArgs e) { try { btDevices = await session.ListBluetoothDevicesAsync(); BtDevices.Items.Clear(); foreach (var d in btDevices) BtDevices.Items.Add($"{d.Name} · {d.Address}{(d.Connected ? " · 已连接" : "")}"); if (btDevices.Count > 0) BtDevices.SelectedIndex = 0; Message.Text = $"发现 {btDevices.Count} 个已配对蓝牙设备"; } catch (Exception ex) { Message.Text = ex.Message; } }
    private void BtDevices_Changed(object sender, SelectionChangedEventArgs e) { int index = BtDevices.SelectedIndex; if (index >= 0 && index < btDevices.Count) BtAddress.Text = btDevices[index].Address; }
    private async void RefreshAdb_Click(object sender, RoutedEventArgs e) { try { adb = await session.ListAdbDevicesAsync(CancellationToken.None); AdbDevices.Items.Clear(); foreach (var d in adb) AdbDevices.Items.Add($"{d.Model ?? "设备"} · {d.Serial} · {d.State}"); if (adb.Count > 0) AdbDevices.SelectedIndex = 0; Message.Text = $"发现 {adb.Count} 个 ADB 设备"; } catch (Exception ex) { Message.Text = ex.Message; } }
    private async void Scan_Click(object sender, RoutedEventArgs e) { try { Message.Text = "正在扫描局域网…"; discovered = await session.DiscoverLanAsync(CancellationToken.None); LanDevices.Items.Clear(); foreach (var d in discovered) LanDevices.Items.Add($"{d.DeviceName} · {d.Host}:{d.TcpPort}"); Message.Text = $"发现 {discovered.Count} 台手机"; } catch (Exception ex) { Message.Text = ex.Message; } }
    private void LanDevices_Changed(object sender, SelectionChangedEventArgs e) { if (LanDevices.SelectedIndex >= 0 && LanDevices.SelectedIndex < discovered.Count) { var d = discovered[LanDevices.SelectedIndex]; Host.Text = d.Host; Port.Text = d.TcpPort.ToString(); } }
    private async void Connect_Click(object sender, RoutedEventArgs e) { try { Message.Text = "正在连接…"; if (Transport.SelectedIndex == 0) { if (AdbDevices.SelectedIndex < 0 || !adb[AdbDevices.SelectedIndex].IsConnected) throw new InvalidOperationException("请选择已授权的 ADB 设备。"); await session.ConnectAdbAsync(adb[AdbDevices.SelectedIndex].Serial, false, CancellationToken.None); } else if (Transport.SelectedIndex == 2) { if (!int.TryParse(RndisPort.Text, out int rndisPort) || rndisPort is < 1 or > 65535) throw new ArgumentException("请输入有效端口。"); await session.ConnectRndisAsync(RndisHost.Text.Trim(), rndisPort, false, CancellationToken.None); } else if (Transport.SelectedIndex == 3) { await session.ConnectBluetoothAsync(BtAddress.Text.Trim(), false, CancellationToken.None); } else { if (!int.TryParse(Port.Text, out int port) || port is < 1 or > 65535) throw new ArgumentException("请输入有效端口。"); await session.ConnectLanAsync(Host.Text.Trim(), port, false, CancellationToken.None); } Message.Text = "已连接"; } catch (Exception ex) { Message.Text = ex.Message; } }
    private IReadOnlyList<RndisAdapterInfo> rndisAdapters = [];
    private async void RefreshRndis_Click(object sender, RoutedEventArgs e)
    {
        try { rndisAdapters = await session.DetectRndisAsync(); RndisAdapters.Items.Clear(); foreach (var a in rndisAdapters) RndisAdapters.Items.Add($"{a.AdapterName} · 本机 {a.LocalIp} · 手机网关 {a.PhoneGatewayIp ?? "未检测到"}"); if (rndisAdapters.Count > 0) RndisAdapters.SelectedIndex = 0; else RndisRouteWarning.IsOpen = false; }
        catch (Exception ex) { Message.Text = ex.Message; }
    }
    private void RndisAdapters_Changed(object sender, SelectionChangedEventArgs e)
    {
        int i = RndisAdapters.SelectedIndex;
        if (i < 0 || i >= rndisAdapters.Count) { RndisRouteWarning.IsOpen = false; return; }
        var a = rndisAdapters[i]; RndisHost.Text = a.PhoneGatewayIp ?? ""; RndisRouteWarning.Message = a.RouteWarning ?? ""; RndisRouteWarning.IsOpen = a.MayHijackDefaultRoute;
    }
    private async void Disconnect_Click(object sender, RoutedEventArgs e) { try { await session.DisconnectAsync(); Message.Text = "已断开"; } catch (Exception ex) { Message.Text = ex.Message; } }
    private async Task RefreshOutputs()
    {
        try
        {
            endpoints = await WasapiRenderer.EnumerateEndpointsAsync();
            endpointError = null;
            endpointCount = endpoints.Count;
            updatingOutputs = true;
            try
            {
                Outputs.Items.Clear();
                Outputs.Items.Add("跟随系统默认");
                int matched = -1;
                for (int i = 0; i < endpoints.Count; i++)
                {
                    var d = endpoints[i];
                    Outputs.Items.Add($"{d.FriendlyName} · {d.MixSampleRate / 1000.0:0.##} kHz");
                    if (selectedEndpointId is not null && string.Equals(d.EndpointId, selectedEndpointId, StringComparison.OrdinalIgnoreCase))
                        matched = i + 1;
                }
                if (selectedEndpointId is null)
                {
                    Outputs.SelectedIndex = 0;
                }
                else if (matched >= 0)
                {
                    Outputs.SelectedIndex = matched;
                }
                else
                {
                    Outputs.Items.Add("已断开的输出设备（请重新选择）");
                    Outputs.SelectedIndex = Outputs.Items.Count - 1;
                }
            }
            finally { updatingOutputs = false; }
        }
        catch (Exception ex) { endpointError = ex.ToString(); Message.Text = "输出设备枚举失败：" + ex.Message; }
    }
    private async void RefreshOutputs_Click(object sender, RoutedEventArgs e) => await RefreshOutputs();
    private async void Outputs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingOutputs || Outputs.SelectedIndex < 0 || Outputs.SelectedIndex > endpoints.Count) return;
        selectedEndpointId = Outputs.SelectedIndex == 0 ? null : endpoints[Outputs.SelectedIndex - 1].EndpointId;
        try { await session.SetOutputEndpointAsync(selectedEndpointId); }
        catch (Exception ex) { Message.Text = ex.Message; }
    }
    private void Mute_Toggled(object sender, RoutedEventArgs e) { if (ready) session.SetLocalMuted(Mute.IsOn); }
    private void LocalVolume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!ready) return;
        LocalVolume.Header = $"手机媒体音量：{(int)Math.Round(LocalVolume.Value)}%";
        session.SetLocalVolume((float)(LocalVolume.Value / 100.0), persist: false);
    }
    private void MicVolume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!ready) return;
        MicVolume.Header = $"手机麦克风音量：{(int)Math.Round(MicVolume.Value)}%";
        session.SetMicVolume((float)(MicVolume.Value / 100.0), persist: false);
    }
    private void AudioVolume_PointerCaptureLost(object sender, PointerRoutedEventArgs e) { if (ready) TryPersistLevels(); }
    private void AudioVolume_LostFocus(object sender, RoutedEventArgs e) { if (ready) TryPersistLevels(); }
    private void TryPersistLevels()
    {
        try { session.PersistAudioLevels(); }
        catch (Exception ex) { Message.Text = "保存音量设置失败：" + ex.Message; }
    }
    private void MutePcSpeakers_Toggled(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        try { session.SetMutePcSpeakersWhenStreaming(MutePcSpeakers.IsOn); }
        catch (Exception ex) { Message.Text = "保存扬声器静音设置失败：" + ex.Message; }
    }
    private void OpenLogs_Click(object sender, RoutedEventArgs e) { try { Directory.CreateDirectory(Logs); Process.Start(new ProcessStartInfo("explorer.exe", Logs) { UseShellExecute = true }); } catch (Exception ex) { Message.Text = ex.Message; } }
}



