using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetClipboardData(uint uFormat);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint GlobalSize(nint hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(nint hMem);

    private IReadOnlyList<VirtualMicCable> cables = [];
    private string? selectedMicId;
    private bool updatingMic, updatingProfile, qrOpen, savedPairingForSelected;
    private ContentDialog? activeQrDialog;
    private CancellationTokenSource? activeQrCts;
    private string? copiedQrOffer, lastRevokeKey;
    private Task clipboardCleanupTask = Task.CompletedTask;
    private int revokeCheckSeq;
    private readonly List<string> presetIds = [];

    internal Task PendingClipboardCleanup => clipboardCleanupTask;

    private void CancelQrDialog()
    {
        try { activeQrCts?.Cancel(); } catch { }
        try { activeQrDialog?.Hide(); } catch (COMException) { }
        ClearCopiedQrOffer();
    }

    private void ClearCopiedQrOffer()
    {
        string? expected = copiedQrOffer;
        if (expected is null) return;
        if (TryClearClipboardIfMatches(expected))
        {
            if (ReferenceEquals(copiedQrOffer, expected)) copiedQrOffer = null;
            return;
        }
        clipboardCleanupTask = RetryClearClipboardAsync(expected);
    }

    private async Task RetryClearClipboardAsync(string expected)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(50).ConfigureAwait(false);
            if (!ReferenceEquals(copiedQrOffer, expected)) return;
            if (TryClearClipboardIfMatches(expected))
            {
                if (ReferenceEquals(copiedQrOffer, expected)) copiedQrOffer = null;
                return;
            }
        }
    }

    private static bool TryClearClipboardIfMatches(string expected)
    {
        const uint cfUnicodeText = 13;
        if (!OpenClipboard(0)) return false;
        try
        {
            nint handle = GetClipboardData(cfUnicodeText);
            if (handle == 0) return true;
            int expectedLen = expected.Length;
            nuint bytes = GlobalSize(handle);
            if (bytes < ((nuint)expectedLen + 1) * 2) return true;
            nint ptr = GlobalLock(handle);
            if (ptr == 0) return true;
            bool matches = false;
            try
            {
                matches = Marshal.ReadInt16(ptr + (nint)expectedLen * 2) == 0 &&
                    string.Equals(Marshal.PtrToStringUni(ptr, expectedLen), expected, StringComparison.Ordinal);
            }
            finally { GlobalUnlock(handle); }
            return !matches || EmptyClipboard();
        }
        finally { CloseClipboard(); }
    }

    private (TransportKind Kind, string Address, int Port)? SelectedLocator()
    {
        if (Transport.SelectedIndex == 0)
            return AdbDevices.SelectedIndex >= 0 && AdbDevices.SelectedIndex < adb.Count
                ? (TransportKind.UsbAdb, adb[AdbDevices.SelectedIndex].Serial, 49160) : null;
        if (Transport.SelectedIndex == 3)
            return !string.IsNullOrWhiteSpace(BtAddress.Text) ? (TransportKind.BtRfcomm, BtAddress.Text.Trim(), 0) : null;
        bool rndis = Transport.SelectedIndex == 2;
        string host = (rndis ? RndisHost.Text : Host.Text).Trim();
        return !string.IsNullOrWhiteSpace(host) && int.TryParse(rndis ? RndisPort.Text : Port.Text, out int port) && port is >= 1 and <= 65535
            ? (rndis ? TransportKind.UsbRndis : TransportKind.LanUdp, host, port) : null;
    }

    private void UpdateRevokeButton(SessionSnapshot s, bool force = false)
    {
        var loc = SelectedLocator();
        string key = $"{s.PairingState}|{loc?.Kind}|{loc?.Address}|{loc?.Port}";
        if (!force && string.Equals(lastRevokeKey, key, StringComparison.Ordinal))
        {
            RevokeButton.IsEnabled = s.PairingState == PairingState.Paired || savedPairingForSelected;
            return;
        }
        lastRevokeKey = key;
        if (s.PairingState == PairingState.Paired)
        {
            savedPairingForSelected = true;
            RevokeButton.IsEnabled = true;
            return;
        }
        if (loc is null)
        {
            savedPairingForSelected = false;
            RevokeButton.IsEnabled = false;
            return;
        }
        int seq = ++revokeCheckSeq;
        var target = loc.Value;
        _ = Task.Run(() => session.HasSavedPairing(target.Kind, target.Address, target.Port)).ContinueWith(t =>
        {
            bool found = t.IsCompletedSuccessfully && t.Result;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closing || seq != revokeCheckSeq) return;
                savedPairingForSelected = found;
                RevokeButton.IsEnabled = session.GetSnapshot().PairingState == PairingState.Paired || found;
            });
        }, TaskScheduler.Default);
    }

    private void UpdatePhase2(SessionSnapshot s)
    {
        UpdatePhase5(s);
        PcLeft.Value = Math.Clamp(s.PcPeakL, 0, 1); PcRight.Value = Math.Clamp(s.PcPeakR, 0, 1);
        MicLeft.Value = Math.Clamp(s.MicPeakL, 0, 1); MicRight.Value = Math.Clamp(s.MicPeakR, 0, 1);
        bool pcOn = s.PcSystem is StreamFlowState.Starting or StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible;
        bool micOn = s.PhoneMic is StreamFlowState.Starting or StreamFlowState.WaitingAuth or StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible;
        bool linkLive = s.LinkState is LinkState.Connected or LinkState.Degraded;
        PcButton.Content = pcOn ? "停止电脑声音推送" : "开始推送电脑声音到手机";
        PcButton.IsEnabled = pcOn ? linkLive : s.LinkState == LinkState.Connected;
        MicButton.Content = micOn ? "停止手机麦克风" : "启用手机麦克风";
        MicButton.IsEnabled = micOn ? linkLive : (s.LinkState == LinkState.Connected && selectedMicId is not null && s.MicOutputEndpointState == OutputEndpointState.Ready);
        PcStatus.Text = $"状态：{s.PcSystem} · 配置：{s.PcAudioConfig}" +
            (s.PcSpeakerRestorePending ? " · 电脑扬声器恢复待重试" : s.PcSpeakerMutedByMimiWire ? " · 已静音电脑扬声器" : "");
        if (s.PcSpeakerRestorePending)
        {
            PcSourceMuteWarning.Title = "电脑扬声器取消静音待重试";
            PcSourceMuteWarning.Message = "目标扬声器当前暂不可用，待设备恢复或重新连接后将自动取消静音。";
            PcSourceMuteWarning.IsOpen = true;
        }
        else
        {
            PcSourceMuteWarning.Title = "已暂停静音电脑扬声器";
            PcSourceMuteWarning.Message = "当前手机媒体 (Stream 1) 正共用此默认扬声器；如需双向同时静音电脑原声，请将 Stream 1 输出切换至耳机或独立声卡。";
            PcSourceMuteWarning.IsOpen = s.PcSourceMuteConflictsWithStream1;
        }
        MicStatus.Text = $"状态：{s.PhoneMic} · 手机授权：{s.PeerMicAuthState} · 输出：{s.MicOutputEndpointState} · 配置：{s.PhoneMicConfig}";
        MediaConfig.Text = $"Stream 1 配置：{s.PhoneMediaConfig}";
        SettingsTransport.Text = $"当前传输：{(s.TransportKind == TransportKind.UsbRndis ? "USB RNDIS" : s.TransportKind == TransportKind.BtRfcomm ? "蓝牙 RFCOMM" : s.TransportKind?.ToString() ?? "未连接")}";
    }

    private async Task RefreshMic()
    {
        try
        {
            cables = (await WasapiRenderer.DetectVirtualMicEndpointsAsync()).Where(c => c.IsKnownVirtualCable).ToArray();
            updatingMic = true;
            try
            {
                MicEndpoints.Items.Clear(); MicEndpoints.Items.Add("未选择（禁止回退到扬声器）");
                int match = -1;
                foreach (var cable in cables)
                {
                    MicEndpoints.Items.Add("[虚拟声卡] " + cable.RenderEndpoint.FriendlyName);
                    if (string.Equals(selectedMicId, cable.RenderEndpoint.EndpointId, StringComparison.OrdinalIgnoreCase)) match = MicEndpoints.Items.Count - 1;
                }
                if (selectedMicId is null) MicEndpoints.SelectedIndex = 0;
                else if (match >= 0) MicEndpoints.SelectedIndex = match;
                else { MicEndpoints.Items.Add("已断开的虚拟声卡（已自动停流防止外放）"); MicEndpoints.SelectedIndex = MicEndpoints.Items.Count - 1; }
                CableInfo.IsOpen = cables.Count == 0;
                UpdateMicHint();
            }
            finally { updatingMic = false; }
        }
        catch (Exception ex) { Message.Text = "虚拟声卡枚举失败：" + ex.Message; }
    }
    private void UpdateMicHint()
    {
        int index = MicEndpoints.SelectedIndex - 1;
        MicHint.Text = index >= 0 && index < cables.Count ? "请在微信 / Discord / OBS 麦克风中选择：" + (cables[index].PairedCaptureHint ?? "对应的虚拟声卡输出（如 CABLE Output）") : "请选择虚拟声卡；未选择时禁止回退到扬声器。";
    }
    private async void RefreshMic_Click(object sender, RoutedEventArgs e) => await RefreshMic();
    private async void MicEndpoints_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingMic || MicEndpoints.SelectedIndex < 0 || MicEndpoints.SelectedIndex > cables.Count) return;
        selectedMicId = MicEndpoints.SelectedIndex == 0 ? null : cables[MicEndpoints.SelectedIndex - 1].RenderEndpoint.EndpointId;
        UpdateMicHint();
        try { await session.SetVirtualMicEndpointAsync(selectedMicId); } catch (Exception ex) { Message.Text = ex.Message; }
    }
    private void MicMute_Toggled(object sender, RoutedEventArgs e) { if (ready) session.SetMicMuted(MicMute.IsOn); }
    private async void Pc_Click(object sender, RoutedEventArgs e)
    {
        try { var state = session.GetSnapshot().PcSystem; if (state is StreamFlowState.Starting or StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible) await session.StopPcAudioAsync(); else await session.StartPcAudioAsync(); } catch (Exception ex) { Message.Text = ex.Message; }
    }
    private async void Mic_Click(object sender, RoutedEventArgs e)
    {
        try { var state = session.GetSnapshot().PhoneMic; if (state is StreamFlowState.Starting or StreamFlowState.WaitingAuth or StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible) await session.StopPhoneMicAsync(); else await session.StartPhoneMicAsync(MicProcessing.SelectedIndex == 0 ? "voice" : "raw"); } catch (Exception ex) { Message.Text = ex.Message; }
    }
    private async void Revoke_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (session.GetSnapshot().PairingState == PairingState.Paired)
                await session.RevokePairingAsync();
            else if (SelectedLocator() is { } loc)
                await session.RevokePairingAsync(loc.Kind, loc.Address, loc.Port);
            UpdateRevokeButton(session.GetSnapshot(), force: true);
        }
        catch (Exception ex) { Message.Text = ex.Message; }
    }

    private async void Qr_Click(object sender, RoutedEventArgs e)
    {
        if (Transport.SelectedIndex == 3) { Message.Text = "蓝牙模式请先完成系统蓝牙配对，再直接点击「连接 / SAS 连接」。"; return; }
        if (qrOpen || sasOpen || closing || Root.XamlRoot is null) return;
        if (!int.TryParse(Transport.SelectedIndex == 2 ? RndisPort.Text : Port.Text, out int port) || port is < 1 or > 65535) { Message.Text = "请输入有效端口。"; return; }
        if (Transport.SelectedIndex == 2 && string.IsNullOrWhiteSpace(RndisHost.Text)) { Message.Text = "请先填写手机 IP 地址。"; return; }
        qrOpen = true;
        using var cts = new CancellationTokenSource();
        activeQrCts = cts;
        try
        {
            var ips = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a)).Select(a => a.ToString()).Distinct().ToArray();
            string offer = session.CreateLanQrOffer(ips, port);
            using var generator = new QRCodeGenerator(); using var data = generator.CreateQrCode(offer, QRCodeGenerator.ECCLevel.M); using var png = new PngByteQRCode(data);
            byte[] bytes = png.GetGraphic(8);
            using var stream = new InMemoryRandomAccessStream(); using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); await writer.FlushAsync(); }
            stream.Seek(0); var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream);
            var countdown = new TextBlock(); var started = DateTimeOffset.UtcNow;
            var clock = DispatcherQueue.CreateTimer(); clock.Interval = TimeSpan.FromSeconds(1); countdown.Text = "有效时间：120 秒";
            var copy = new Button { Content = "复制配对文本（不入历史/不同步云端）" }; copy.Click += (_, _) => { var package = new DataPackage(); package.SetText(offer); var opts = new ClipboardContentOptions { IsRoamable = false, IsAllowedInHistory = false }; if (Clipboard.SetContentWithOptions(package, opts)) copiedQrOffer = offer; };
            var panel = new StackPanel { Spacing = 12 }; panel.Children.Add(new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White), Width = 240, Height = 240, Child = new Image { Source = bitmap, Width = 240, Height = 240 } }); panel.Children.Add(new TextBlock { Text = "扫码后，请先在连接配置中填写手机 IP 和端口。", TextWrapping = TextWrapping.Wrap }); panel.Children.Add(countdown); panel.Children.Add(copy);
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "扫码配对（双向认证）", Content = panel, PrimaryButtonText = "手机已扫码，开始连接", CloseButtonText = "取消" };
            activeQrDialog = dialog;
            clock.Tick += (_, _) => { int remaining = Math.Max(0, 120 - (int)(DateTimeOffset.UtcNow - started).TotalSeconds); countdown.Text = $"有效时间：{remaining} 秒"; if (remaining == 0) { dialog.IsPrimaryButtonEnabled = false; copy.IsEnabled = false; clock.Stop(); ClearCopiedQrOffer(); } }; clock.Start();
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    string host = (Transport.SelectedIndex == 2 ? RndisHost.Text : Host.Text).Trim();
                    if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("请先填写手机 IP 地址。");
                    if (Transport.SelectedIndex == 2) await session.ConnectRndisQrAsync(host, port, cts.Token);
                    else await session.ConnectLanQrAsync(host, port, cts.Token);
                    Message.Text = "已连接";
                }
                catch (Exception ex) { args.Cancel = true; Message.Text = ex.Message; }
                finally { deferral.Complete(); }
            };
            dialog.CloseButtonClick += (_, _) => { try { cts.Cancel(); } catch { } };
            try { await dialog.ShowAsync(); } finally { clock.Stop(); session.CancelLanQrOffer(); ClearCopiedQrOffer(); }
        }
        catch (Exception ex) { session.CancelLanQrOffer(); ClearCopiedQrOffer(); Message.Text = ex.Message; }
        finally
        {
            activeQrDialog = null;
            activeQrCts = null;
            qrOpen = false;
        }
    }

    private void InitializeProfiles()
    {
        updatingProfile = true;
        foreach (var item in AudioPresets.All) { presetIds.Add(item.Key); Preset.Items.Add(item.Value.Label); }
        presetIds.Add("custom"); Preset.Items.Add("自定义参数");
        var settings = session.GetAudioSettings(); Preset.SelectedIndex = Math.Max(0, presetIds.IndexOf(settings.ActivePreset)); ShowProfile(settings); updatingProfile = false;
    }
    private void ShowProfile(AudioSettings settings)
    {
        var p = settings.Custom;
        if (settings.ActivePreset != "custom" && AudioPresets.All.TryGetValue(settings.ActivePreset, out var preset))
        {
            var transport = session.GetSnapshot().TransportKind ?? TransportKind.UsbAdb;
            try
            {
                var resolved = AudioPresets.Resolve(settings, transport);
                p = new CustomAudioProfile(resolved.Codec, preset.OpusApp ?? "audio", resolved.FrameMs, preset.BitrateKbps ?? 160, resolved.RedDepth, preset.BufferMode, preset.TargetBufMs, preset.MaxBufMs);
            }
            catch (ArgumentException)
            {
                p = new CustomAudioProfile(preset.Codec, preset.OpusApp ?? "audio", preset.FrameMsUsb ?? preset.FrameMsLan ?? preset.FrameMsBt ?? 10, preset.BitrateKbps ?? 160, preset.RedDepthUdp, preset.BufferMode, preset.TargetBufMs, preset.MaxBufMs);
            }
        }
        Codec.SelectedIndex = p.Codec == "opus" ? 0 : 1; OpusMode.SelectedIndex = p.OpusApp == "audio" ? 0 : 1; Frame.SelectedIndex = p.FrameMs == 5 ? 0 : p.FrameMs == 10 ? 1 : 2; Bitrate.Value = p.BitrateKbps; Red.SelectedIndex = p.RedDepthUdp; BufferMode.SelectedIndex = p.BufferMode == "adaptive" ? 0 : 1; TargetBuffer.Value = p.TargetBufMs; MaxBuffer.Value = p.MaxBufMs; ProfileGain.Value = p.GainDb; Limiter.IsOn = p.LimiterEnabled; foreach (var control in ProfilePanel.Children.OfType<Control>()) control.IsEnabled = settings.ActivePreset == "custom";
    }
    private async void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingProfile || Preset.SelectedIndex < 0) return;
        var settings = session.GetAudioSettings() with { ActivePreset = presetIds[Preset.SelectedIndex] };
        try { await session.ApplyAudioSettingsAsync(settings); ShowProfile(settings); ProfileMessage.Text = "配置已应用"; } catch (Exception ex) { var current = session.GetAudioSettings(); updatingProfile = true; Preset.SelectedIndex = presetIds.IndexOf(current.ActivePreset); ShowProfile(current); updatingProfile = false; ProfileMessage.Text = "无法应用配置：" + ex.Message; }
    }
    private async void ApplyProfile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = session.GetAudioSettings();
            if (presetIds[Preset.SelectedIndex] == "custom") settings = settings with { ActivePreset = "custom", Custom = new CustomAudioProfile(Codec.SelectedIndex == 0 ? "opus" : "pcm16", OpusMode.SelectedIndex == 0 ? "audio" : "restricted_lowdelay", Frame.SelectedIndex == 0 ? 5 : Frame.SelectedIndex == 1 ? 10 : 20, (int)Bitrate.Value, Red.SelectedIndex, BufferMode.SelectedIndex == 0 ? "adaptive" : "fixed", (int)TargetBuffer.Value, (int)MaxBuffer.Value, (float)ProfileGain.Value, Limiter.IsOn) };
            await session.ApplyAudioSettingsAsync(settings); ProfileMessage.Text = "配置已应用";
        }
        catch (ArgumentException ex) { ProfileMessage.Text = "参数无效，请检查缓冲范围及编码设置（UDP PCM16 使用 5 ms）：" + ex.Message; }
        catch (Exception ex) { ProfileMessage.Text = "无法应用配置：" + ex.Message; }
    }
}
