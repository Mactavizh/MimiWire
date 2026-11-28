using System.Diagnostics;
using System.Runtime.InteropServices;
using H.NotifyIcon;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MimiWire.Core.Audio;
using MimiWire.Core.Native;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.App;
public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint FindWindowW(string className, string? title);
    private readonly MimiWireClientSession session;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private readonly bool smoke;
    private bool ready, quitting, closing, closedCleanly, sasOpen, trayAvailable, updatingOutputs;
    private int ticks, endpointCount;
    private string? endpointError, selectedEndpointId, activeSasCode;
    private ContentDialog? activeSasDialog;
    private IReadOnlyList<AdbDeviceInfo> adb = [];
    private IReadOnlyList<DiscoveredDevice> discovered = [];
    private IReadOnlyList<RenderEndpoint> endpoints = [];
    private string Logs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "logs");
    public MainWindow(bool smokeTest)
    {
        smoke = smokeTest;
        InitializeComponent();
        ExtendsContentIntoTitleBar = true; SetTitleBar(TitleBar);
        string? identity = smoke ? Path.Combine(App.AppDirectory, "obj", "smoke-identity.json") : null;
        string? log = smoke ? Path.Combine(App.AppDirectory, "obj", "smoke.jsonl") : null;
        session = new MimiWireClientSession(identity, log);
        AbiStatus.Text = "核心库 ABI：接收器已初始化";
        trayAvailable = FindWindowW("Shell_TrayWnd", null) != 0;
        if (trayAvailable)
        {
            Tray.IconSource = new GeneratedIconSource { Text = "M", Foreground = new SolidColorBrush(Colors.White), Background = new SolidColorBrush(Colors.DarkSlateBlue) };
            var menu = new MenuFlyout();
            var show = new MenuFlyoutItem { Text = "显示主窗口" }; show.Click += (_, _) => { AppWindow.Show(); Activate(); }; menu.Items.Add(show);
            var mute = new MenuFlyoutItem { Text = "静音切换" }; mute.Click += (_, _) => Mute.IsOn = !Mute.IsOn; menu.Items.Add(mute);
            var exit = new MenuFlyoutItem { Text = "退出 MimiWire" }; exit.Click += (_, _) => { quitting = true; Close(); }; menu.Items.Add(exit);
            Tray.ContextFlyout = menu; Tray.ForceCreate(false);
        }
        else { Root.Children.Remove(Tray); MinimizeToTray.IsEnabled = false; }
        AppWindow.Closing += async (_, e) =>
        {
            if (!quitting && !smoke && trayAvailable && MinimizeToTray.IsOn)
            {
                e.Cancel = true;
                AppWindow.Hide();
                return;
            }
            if (closedCleanly) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            timer?.Stop();
            try { activeSasDialog?.Hide(); } catch (COMException) { }
            try { await session.DisposeAsync(); }
            catch { }
            finally
            {
                if (trayAvailable) Tray.Dispose();
                closedCleanly = true;
                Close();
            }
        };
        Closed += (_, _) => { timer?.Stop(); };
        Nav.SelectedItem = Nav.MenuItems[0];
        timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromMilliseconds(1000.0 / 30); timer.Tick += Timer_Tick; timer.Start();
        ready = true;
        Root.Loaded += async (_, _) =>
        {
            await RefreshOutputs();
            if (smoke)
            {
                var delay = DispatcherQueue.CreateTimer(); delay.Interval = TimeSpan.FromSeconds(1.2); delay.IsRepeating = false;
                delay.Tick += (_, _) => { bool passed = Root.IsLoaded && endpointCount > 0 && string.IsNullOrEmpty(endpointError); App.WriteSmoke(new { passed, endpointCount, endpointError, uiLoaded = Root.IsLoaded, trayShellAvailable = trayAvailable, trayRegistered = trayAvailable && Tray.IsCreated }); Environment.ExitCode = passed ? 0 : 1; quitting = true; Close(); };
                delay.Start();
            }
        };
    }
    private void Timer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        var s = session.GetSnapshot(); LeftMeter.Value = Math.Clamp(s.PeakL, 0, 1); RightMeter.Value = Math.Clamp(s.PeakR, 0, 1);
        if (++ticks % 15 != 0) return;
        StatusText.Text = $"连接：{s.LinkState}    配对：{s.PairingState}    {s.ConnectedDevice?.DeviceName ?? "未连接设备"}    {(s.TransportKind == TransportKind.UsbAdb ? "USB ADB" : s.TransportKind == TransportKind.LanUdp ? "LAN Wi-Fi" : "—")}";
        ConnectionDetails.Text = $"RTT：{(s.RttMs is double r ? r.ToString("F1") : "—")} ms    缓冲水位：{s.ReceiverStats.ActualBufMs:F1} ms";
        AudioStatus.Text = DescribeAudio(s);
        var x = s.ReceiverStats;
        double total = (double)x.RxPackets + x.PlcFrames;
        double plcPct = total > 0 ? x.PlcFrames * 100.0 / total : 0.0;
        Metrics.Text = $"RTT：{(s.RttMs is double rtt ? rtt.ToString("F1") : "—")} ms\n网络抖动：{x.JitterMs:F1} ms\n目标缓冲 / 实际水位：{x.TargetBufMs:F1} / {x.ActualBufMs:F1} ms\n时钟漂移：{x.DriftPpm:F1} ppm    重采样比：{x.ResampleRatio:F6}\n收包：{x.RxPackets}    晚包 / 丢包：{x.RxLatePackets} / {x.RxLostPackets}\nRED 恢复：{x.RedRecovered}    PLC 帧：{x.PlcFrames}（{plcPct:0.00}%）\n欠载 / 溢出：{x.Underruns} / {x.Overruns}\n认证失败 / 重放拦截：{s.AuthFailures} / {s.ReplaysDropped}";
        if (activeSasDialog is not null && (s.PairingState != PairingState.PairingPending || s.SasCode != activeSasCode))
        {
            try { activeSasDialog.Hide(); } catch (COMException) { }
        }
        if (!sasOpen && !closing && Root.XamlRoot is not null && s.PairingState == PairingState.PairingPending && !string.IsNullOrEmpty(s.SasCode))
            _ = ShowSas(s.SasCode);
    }
    private static string DescribeAudio(SessionSnapshot s)
    {
        if (s.OutputEndpointState == OutputEndpointState.EndpointMissing) return "电脑输出设备已断开，请重新选择";
        if (s.PeerCaptureState is PeerCaptureAuthState.AwaitingUserConsent or PeerCaptureAuthState.NotGranted or PeerCaptureAuthState.RevokedBySystem || s.PhoneMedia == StreamFlowState.WaitingAuth) return "等待手机授权";
        return s.PhoneMedia switch { StreamFlowState.ActiveSilent => "捕获已启动，当前未检测到声音", StreamFlowState.ActiveAudible => "音频传输中", StreamFlowState.Starting => "正在启动音频捕获", StreamFlowState.ErrorRecoverable => "音频暂时中断，正在恢复", StreamFlowState.ErrorActionRequired => "音频需要操作，请检查手机授权", _ => $"音频未启动 · 手机授权：{s.PeerCaptureState} · 输出：{s.OutputEndpointState}" };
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
            if (current.PairingState == PairingState.PairingPending && current.SasCode == code)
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
    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args) { if (HomePage == null) return; var tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString(); HomePage.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed; DiagnosticsPage.Visibility = tag == "diagnostics" ? Visibility.Visible : Visibility.Collapsed; SettingsPage.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed; }
    private void Transport_Changed(object sender, SelectionChangedEventArgs e) { if (UsbPanel == null || LanPanel == null) return; UsbPanel.Visibility = Transport.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed; LanPanel.Visibility = Transport.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed; }
    private async void RefreshAdb_Click(object sender, RoutedEventArgs e) { try { adb = await session.ListAdbDevicesAsync(CancellationToken.None); AdbDevices.Items.Clear(); foreach (var d in adb) AdbDevices.Items.Add($"{d.Model ?? "设备"} · {d.Serial} · {d.State}"); if (adb.Count > 0) AdbDevices.SelectedIndex = 0; Message.Text = $"发现 {adb.Count} 个 ADB 设备"; } catch (Exception ex) { Message.Text = ex.Message; } }
    private async void Scan_Click(object sender, RoutedEventArgs e) { try { Message.Text = "正在扫描局域网…"; discovered = await session.DiscoverLanAsync(CancellationToken.None); LanDevices.Items.Clear(); foreach (var d in discovered) LanDevices.Items.Add($"{d.DeviceName} · {d.Host}:{d.TcpPort}"); Message.Text = $"发现 {discovered.Count} 台手机"; } catch (Exception ex) { Message.Text = ex.Message; } }
    private void LanDevices_Changed(object sender, SelectionChangedEventArgs e) { if (LanDevices.SelectedIndex >= 0 && LanDevices.SelectedIndex < discovered.Count) { var d = discovered[LanDevices.SelectedIndex]; Host.Text = d.Host; Port.Text = d.TcpPort.ToString(); } }
    private async void Connect_Click(object sender, RoutedEventArgs e) { try { Message.Text = "正在连接…"; if (Transport.SelectedIndex == 0) { if (AdbDevices.SelectedIndex < 0 || !adb[AdbDevices.SelectedIndex].IsConnected) throw new InvalidOperationException("请选择已授权的 ADB 设备。"); await session.ConnectAdbAsync(adb[AdbDevices.SelectedIndex].Serial, false, CancellationToken.None); } else { if (!int.TryParse(Port.Text, out int port) || port is < 1 or > 65535) throw new ArgumentException("请输入有效端口。"); await session.ConnectLanAsync(Host.Text.Trim(), port, false, CancellationToken.None); } Message.Text = "已连接"; } catch (Exception ex) { Message.Text = ex.Message; } }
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
    private async Task UpdateConfig() { if (!ready) return; ushort target = Buffer.SelectedIndex switch { 1 => 20, 2 => 80, _ => 40 }; try { await session.UpdateReceiverConfigAsync(new MwReceiverConfig(target, 20, 120, (byte)(Adaptive.IsOn ? 1 : 0), (float)Gain.Value, 1)); } catch (Exception ex) { Message.Text = ex.Message; } }
    private async void Config_Changed(object sender, SelectionChangedEventArgs e) => await UpdateConfig();
    private async void Config_Toggled(object sender, RoutedEventArgs e) => await UpdateConfig();
    private async void Gain_Changed(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e) => await UpdateConfig();
    private void OpenLogs_Click(object sender, RoutedEventArgs e) { try { Directory.CreateDirectory(Logs); Process.Start(new ProcessStartInfo("explorer.exe", Logs) { UseShellExecute = true }); } catch (Exception ex) { Message.Text = ex.Message; } }
}


