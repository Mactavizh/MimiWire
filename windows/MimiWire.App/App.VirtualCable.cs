using Microsoft.UI.Dispatching;
using MimiWire.Core.Audio;

namespace MimiWire.App;

public partial class App
{
    private Task? virtualCableOperation;
    private readonly VirtualCableManager virtualCableManager = new(new DefaultAudioDeviceRestorer());
    private readonly SemaphoreSlim virtualCableRecovery = new(1);
    private PendingVirtualCableChange? pendingVirtualCableChange;
    private bool manualMicSelectedDuringInstall;
    private Task pendingManualMicPersist = Task.CompletedTask;
    private string? cableRecoveryNotice;
    internal bool VirtualCableBusy => virtualCableOperation is { IsCompleted: false };
    internal bool VirtualCableRecoveryPending => pendingVirtualCableChange is { Stage: not PendingVirtualCableStage.Completed };
    internal bool VirtualCablePendingRestart => pendingVirtualCableChange is { Stage: PendingVirtualCableStage.Confirmed };
    internal bool VirtualCableInstallPending => VirtualCablePendingRestart && pendingVirtualCableChange?.Install == true;
    internal string? VirtualCableNotice { get; private set; }
    internal bool OfferVirtualCableHomepage { get; private set; }

    internal static RenderEndpoint? FindVbCable(IEnumerable<RenderEndpoint> endpoints) =>
        endpoints.Where(endpoint => DefaultAudioDeviceRestorer.IsVbCable(endpoint.AdapterName))
            .OrderByDescending(endpoint => endpoint.FriendlyName.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

    private void InitializeVirtualCableRecovery()
    {
        try { pendingVirtualCableChange = virtualCableManager.LoadPendingChange(); }
        catch (Exception)
        {
            VirtualCableNotice = "暂时无法读取上次的虚拟声卡变更记录。";
            OfferVirtualCableHomepage = true;
        }
        Session.AudioDeviceInventoryChanged += OnVirtualCableInventoryChanged;
        _ = ObserveVirtualCablesAsync();
    }

    private void OnVirtualCableInventoryChanged(object? sender, AudioDeviceInventoryChange change) =>
        trayHost?.DispatcherQueue.TryEnqueue(() =>
        {
            if (!VirtualCableBusy || pendingVirtualCableChange is { Stage: PendingVirtualCableStage.Confirmed })
                _ = ObserveVirtualCablesAsync();
        });

    internal void StartVirtualCableChange(bool install)
    {
        if (exiting || VirtualCableBusy || VirtualCableRecoveryPending) return;
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        OfferVirtualCableHomepage = false;
        cableRecoveryNotice = null;
        manualMicSelectedDuringInstall = false;
        VirtualCableNotice = "正在下载…";
        virtualCableOperation = ChangeAsync();
        mainWindow?.UpdateVirtualCableRow();

        async Task ChangeAsync()
        {
            try
            {
                await virtualCableRecovery.WaitAsync();
                try
                {
                    if (pendingVirtualCableChange is { Stage: PendingVirtualCableStage.Completed } stale)
                    {
                        int? cleaned = await virtualCableManager.TryCompletePendingChangeAsync(
                            stale, false, false, () => Task.CompletedTask);
                        if (cleaned != 0)
                            throw new IOException("Previous VB-Cable recovery journal is still locked.");
                        pendingVirtualCableChange = null;
                    }
                }
                finally { virtualCableRecovery.Release(); }

                bool allowAutoSelectMic = install && SelectedMicEndpointId is null;
                var result = await Task.Run(() => virtualCableManager.ChangeAsync(install, progress => dispatcher.TryEnqueue(() =>
                {
                    VirtualCableNotice = progress switch
                    {
                        VirtualCableProgress.Downloading => "正在下载…",
                        VirtualCableProgress.WaitingForInstaller => install ? "等待授权安装…" : "等待授权卸载…",
                        _ => "正在恢复默认设备…"
                    };
                    mainWindow?.UpdateVirtualCableRow();
                }), autoSelectCableMic: allowAutoSelectMic));

                if (result.UnrestoredDefaults > 0)
                    cableRecoveryNotice = "部分原默认音频设备未能恢复，请检查 Windows 声音设置。";
                if (result.Cancelled)
                {
                    pendingVirtualCableChange = result.PendingChange;
                    VirtualCableNotice = "已取消管理员授权";
                }
                else if (result.PendingChange is null or { Stage: not PendingVirtualCableStage.Confirmed })
                {
                    pendingVirtualCableChange = result.PendingChange;
                    VirtualCableNotice = $"驱动程序返回错误（{result.ExitCode}）。";
                    OfferVirtualCableHomepage = true;
                }
                else
                {
                    var pending = result.PendingChange;
                    if (pending is { Install: true, AutoSelectCableMic: true } &&
                        (manualMicSelectedDuringInstall || SelectedMicEndpointId is not null))
                    {
                        pending = await Task.Run(() => virtualCableManager.DisableAutoSelectCableMic(pending));
                    }
                    pendingVirtualCableChange = pending;
                    VirtualCableNotice = null;
                    await ObserveVirtualCablesAsync();
                }
            }
            catch (VirtualCableVerificationException ex)
            {
                VirtualCableNotice = ex.Failure switch
                {
                    VirtualCableVerificationFailure.PublisherMismatch =>
                        "安装程序数字签名发布者不是 VB-Audio，已停止运行，请前往官网手动下载。",
                    VirtualCableVerificationFailure.CertificateRevoked =>
                        "安装程序的数字证书已被吊销，已停止运行，请前往官网确认最新版本。",
                    VirtualCableVerificationFailure.RevocationCheckUnavailable =>
                        "当前无法完成证书吊销状态检查（请检查网络连接或代理设置），已停止运行，也可前往官网手动下载。",
                    _ =>
                        "无法验证安装程序的数字签名，已停止运行，请前往官网手动下载。"
                };
                OfferVirtualCableHomepage = true;
            }
            catch (Exception)
            {
                VirtualCableNotice = "暂时无法完成操作，可以到官网手动处理。";
                OfferVirtualCableHomepage = true;
            }
            finally
            {
                virtualCableOperation = null;
                mainWindow?.RefreshAfterVirtualCable();
            }
        }
    }

    internal void NotifyManualMicSelection(string? endpointId)
    {
        if (exiting || endpointId is null) return;
        manualMicSelectedDuringInstall = true;
        if (pendingVirtualCableChange is not { Install: true, AutoSelectCableMic: true }) return;
        pendingManualMicPersist = PersistManualMicSelectionAsync(pendingManualMicPersist);
    }

    private async Task PersistManualMicSelectionAsync(Task previous)
    {
        try { await previous; } catch (Exception) { }
        await virtualCableRecovery.WaitAsync();
        try
        {
            // Complete an already-accepted manual S3 choice even if app shutdown started while waiting for the lock.
            if (pendingVirtualCableChange is not { Install: true, AutoSelectCableMic: true } pending) return;
            pendingVirtualCableChange = await Task.Run(() => virtualCableManager.DisableAutoSelectCableMic(pending));
        }
        catch (Exception) { }
        finally { virtualCableRecovery.Release(); }
    }

    internal string? GetVirtualCableNotice()
    {
        if (cableRecoveryNotice is null) return VirtualCableNotice;
        return VirtualCableNotice is null ? cableRecoveryNotice : $"{VirtualCableNotice} {cableRecoveryNotice}";
    }

    private async Task ObserveVirtualCablesAsync()
    {
        if (exiting || pendingVirtualCableChange is null) return;
        await virtualCableRecovery.WaitAsync();
        try
        {
            if (exiting || pendingVirtualCableChange is not { } pending) return;
            bool confirmed = pending.Stage == PendingVirtualCableStage.Confirmed;
            var endpoints = confirmed ? await WasapiRenderer.EnumerateEndpointsAsync() : [];
            var cable = FindVbCable(endpoints);
            if (confirmed && pending.Install != (cable is not null)) return;
            bool capturePresent = confirmed &&
                await Task.Run(DefaultAudioDeviceRestorer.HasActiveVbCableCapture);
            int? unrestored = await virtualCableManager.TryCompletePendingChangeAsync(pending,
                cable is not null, capturePresent, async () =>
                {
                    string? previous = SelectedMicEndpointId;
                    bool select = pending.Install && pending.AutoSelectCableMic && previous is null;
                    bool remove = !pending.Install && previous is not null &&
                        !endpoints.Any(endpoint => endpoint.EndpointId.Equals(previous, StringComparison.OrdinalIgnoreCase));
                    if (!select && !remove) return;

                    try { await Session.SetVirtualMicEndpointAsync(cable?.EndpointId); }
                    catch (OperationCanceledException) when (SelectedMicEndpointId != previous) { return; }
                    if (SelectedMicEndpointId != previous) return;
                    if (select && Session.GetSnapshot().VirtualMicEndpointState != Core.Session.VirtualMicEndpointState.Ready)
                        throw new InvalidOperationException("CABLE Input is not ready.");
                    SelectedMicEndpointId = cable?.EndpointId;
                    VirtualCableNotice = select ? "已为手机麦克风选中 CABLE Input。" : "原虚拟声卡已移除，可在首页重新选择。";
                });
            if (unrestored is null)
            {
                pendingVirtualCableChange = virtualCableManager.LoadPendingChange() ?? pendingVirtualCableChange;
                return;
            }
            if (unrestored == 0) pendingVirtualCableChange = null;
            cableRecoveryNotice = unrestored > 0 ? "部分原默认音频设备暂未恢复，请检查 Windows 声音设置。" : null;
            mainWindow?.RefreshAfterVirtualCable();
        }
        catch (Exception)
        {
            cableRecoveryNotice = "暂时无法完成虚拟声卡恢复，请检查 Windows 声音设置和首页设备选择。";
            mainWindow?.UpdateVirtualCableRow();
        }
        finally { virtualCableRecovery.Release(); }
    }
}
