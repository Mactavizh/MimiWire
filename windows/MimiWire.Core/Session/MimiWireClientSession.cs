using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Telemetry;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public sealed partial class MimiWireClientSession : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly IdentityStore _identity;
    private readonly CoreReceiver _receiver;
    private readonly AudioOutputPump _pump;
    private readonly CoreReceiver _micReceiver;
    private readonly AudioOutputPump _micPump;
    private readonly SettingsStore _settingsStore;
    private AudioSettings _audioSettings;
    private bool _settingsDirty;
    private readonly PcSpeakerMuteController? _pcMuteController;
    private readonly JsonlTelemetryWriter _telemetry;
    private readonly bool _silentSink;
    private SessionSnapshot _snapshot = new();
    private WasapiRenderer? _renderer;
    private EndpointStatus _endpoint = new(OutputEndpointState.FollowingDefault, null);
    private Task? _run;
    private CancellationTokenSource? _connection;
    private TaskCompletionSource<bool>? _sas;
    private string? _locator;
    private bool _disposed;

    private sealed record Target(string Locator, TransportKind Kind, Func<CancellationToken, Task<MediaTransport>> Open);
    private readonly record struct Inbound(DecodedFrame Frame, FrameLink Link, ulong ArrivalUs);

    public MimiWireClientSession(string? identityPath = null, string? telemetryPath = null, bool silentSink = false)
        : this(identityPath, telemetryPath, silentSink, settingsPath: null, ephemeralIdentity: false)
    { }

    public MimiWireClientSession(string? identityPath, string? telemetryPath, bool silentSink, string? settingsPath,
        bool ephemeralIdentity = false)
        : this(identityPath, telemetryPath, silentSink, settingsPath, ephemeralIdentity, muteBackend: null, pendingMutePath: null)
    { }

    internal MimiWireClientSession(string? identityPath, string? telemetryPath, bool silentSink, string? settingsPath,
        bool ephemeralIdentity, IEndpointMuteBackend? muteBackend, string? pendingMutePath)
    {
        _identity = new IdentityStore(ephemeralIdentity ? null : identityPath, ephemeral: ephemeralIdentity);
        _settingsStore = new SettingsStore(settingsPath, ephemeral: ephemeralIdentity || (settingsPath is null && identityPath is not null));
        _audioSettings = _settingsStore.Load();
        _snapshot = _snapshot with
        {
            ActivePresetId = _audioSettings.ActivePreset,
            LocalVolume = _audioSettings.PhoneMediaVolume,
            MicVolume = _audioSettings.PhoneMicVolume,
            MutePcSpeakersWhenStreaming = _audioSettings.MutePcSpeakersWhenStreaming
        };
        var receiverConfig = AudioPresets.Receiver(_audioSettings);
        _receiver = new CoreReceiver(receiverConfig);
        _pump = new AudioOutputPump(_receiver) { Gain = _audioSettings.PhoneMediaVolume };
        _silentSink = silentSink;
        try
        {
            _micReceiver = new CoreReceiver(receiverConfig);
            _micPump = new AudioOutputPump(_micReceiver) { Gain = _audioSettings.PhoneMicVolume };
            _telemetry = new JsonlTelemetryWriter(telemetryPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "logs",
                $"pc-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl"));
            if (!silentSink || muteBackend is not null)
            {
                var backend = muteBackend ?? new WasapiEndpointMuteBackend();
                bool ephemeralJournal = muteBackend is not null && pendingMutePath is null && _settingsStore.IsEphemeral;
                try { _pcMuteController = new PcSpeakerMuteController(backend, pendingMutePath, ephemeralJournal); }
                catch { backend.Dispose(); throw; }
                _pcMuteController.StateChanged += OnPcSpeakerMuteChanged;
                _pcMuteController.DefaultRenderEndpointChanged += OnPcSpeakerMuteChanged;
                if (_pcMuteController.IsMutedByController || _pcMuteController.IsRestorePending)
                    _snapshot = _snapshot with
                    {
                        PcSpeakerMutedByMimiWire = _pcMuteController.IsMutedByController,
                        PcSpeakerRestorePending = _pcMuteController.IsRestorePending
                    };
            }
        }
        catch
        {
            _telemetry?.Dispose();
            _micReceiver?.Dispose();
            _receiver.Dispose();
            throw;
        }
        if (silentSink)
        {
            if (muteBackend is null)
                _endpoint = new(OutputEndpointState.Ready, null);
            _micEndpoint = new(OutputEndpointState.Ready, null);
        }
    }

    public SessionSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            PublishMicEndpointRecovery();
            var peaks = _pump.Peaks;
            var micPeaks = _micPump.Peaks;
            var endpoint = Volatile.Read(ref _endpoint);
            var micEndpoint = Volatile.Read(ref _micEndpoint);
            var capture = _pcSender?.Capture;
            var pcMic = _pcMicSender?.Capture;
            return _snapshot with { PeakL = peaks.Left, PeakR = peaks.Right,
                OutputEndpointState = endpoint.State, ActiveOutputEndpoint = endpoint.Endpoint,
                PcPeakL = capture?.PeakL ?? 0, PcPeakR = capture?.PeakR ?? 0,
                PcMicPeakL = pcMic?.PeakL ?? 0, PcMicPeakR = pcMic?.PeakR ?? 0,
                MicPeakL = micPeaks.Left, MicPeakR = micPeaks.Right,
                MicOutputEndpointState = micEndpoint.State, ActiveMicEndpoint = micEndpoint.Endpoint };
        }
    }

    public async Task<IReadOnlyList<DiscoveredDevice>> DiscoverLanAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_snapshot.LinkState is LinkState.Idle or LinkState.Disconnected)
                Publish(s => s with { LinkState = LinkState.Discovering, StatusMessage = "Discovering phones" });
        }
        try
        {
            var (id, key) = _identity.Open();
            key.Dispose();
            return await LanDiscovery.DiscoverAsync(id, ct).ConfigureAwait(false);
        }
        finally
        {
            Publish(s => s.LinkState != LinkState.Discovering ? s :
                s with { LinkState = LinkState.Idle, StatusMessage = "Discovery finished" });
        }
    }

    public Task<IReadOnlyList<AdbDeviceInfo>> ListAdbDevicesAsync(CancellationToken ct) =>
        AdbForwardTransport.ListDevicesAsync(ct);

    public Task<IReadOnlyList<BluetoothDeviceInfo>> ListBluetoothDevicesAsync(CancellationToken ct = default) =>
        BluetoothRfcommTransport.ListPairedDevicesAsync(ct);

    public Task<IReadOnlyList<RndisAdapterInfo>> DetectRndisAsync(CancellationToken ct = default) =>
        RndisDetector.DetectAsync(ct);

    public Task ConnectLanAsync(string host, int tcpPort, bool autoAcceptSas, CancellationToken ct) =>
        ConnectAsync(SplitUdpTarget(TransportKind.LanUdp, host, tcpPort), autoAcceptSas, null, ct);

    public Task ConnectRndisAsync(string host, int tcpPort, bool autoAcceptSas, CancellationToken ct) =>
        ConnectAsync(SplitUdpTarget(TransportKind.UsbRndis, host, tcpPort), autoAcceptSas, null, ct);

    public Task ConnectAdbAsync(string serial, bool autoAcceptSas, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        return ConnectAsync(new Target(FormatLocator(TransportKind.UsbAdb, serial, 49160), TransportKind.UsbAdb,
            async token => await AdbForwardTransport.ConnectAsync(serial, token).ConfigureAwait(false)), autoAcceptSas, null, ct);
    }

    public Task ConnectBluetoothAsync(string address, bool autoAcceptSas, CancellationToken ct) =>
        ConnectAsync(new Target(FormatLocator(TransportKind.BtRfcomm, address, 0), TransportKind.BtRfcomm,
            async token => await BluetoothRfcommTransport.ConnectAsync(address, token).ConfigureAwait(false)),
            autoAcceptSas, null, ct);

    public async Task SwitchTransportAsync(TransportKind nextKind, string address, int port = 49160,
        bool autoAcceptSas = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        address = address.Trim();
        if (nextKind is TransportKind.LanUdp or TransportKind.UsbRndis)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        }
        ValidateAutoSas(autoAcceptSas);
        ct.ThrowIfCancellationRequested();
        Task? oldRun;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            oldRun = _run;
        }

        string? rndisConnectHost = null;
        switch (nextKind)
        {
            case TransportKind.UsbAdb:
                var adbDevices = await ListAdbDevicesAsync(ct).ConfigureAwait(false);
                if (!adbDevices.Any(device => device.IsConnected && device.Serial == address))
                    throw new IOException($"ADB device '{address}' is unavailable.");
                break;
            case TransportKind.BtRfcomm:
                if (!BluetoothRfcommTransport.TryParseAddress(address, out ulong mac))
                    throw new IOException("Invalid Bluetooth MAC address.");
                var bluetoothDevices = await ListBluetoothDevicesAsync(ct).ConfigureAwait(false);
                if (!bluetoothDevices.Any(device => BluetoothRfcommTransport.TryParseAddress(device.Address, out ulong paired) &&
                    paired == mac))
                    throw new IOException($"Bluetooth device '{address}' is unavailable.");
                break;
            case TransportKind.UsbRndis:
            case TransportKind.LanUdp:
                if (Uri.CheckHostName(address) == UriHostNameType.Unknown)
                    throw new ArgumentException("Invalid phone hostname or IP address.", nameof(address));
                if (nextKind == TransportKind.UsbRndis)
                {
                    rndisConnectHost = await Task.Run(() => RndisDetector.ResolveRndisAddress(address), ct).ConfigureAwait(false)
                        ?? throw new IOException("Selected host does not route over an active USB RNDIS adapter.");
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(nextKind));
        }

        bool restorePcAudio, pcAudioTone, restorePcMic, pcMicTone;
        string? originalFingerprint;
        int audioStopEpoch, micStopEpoch;
        Task disconnect;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run != oldRun || (_run is { IsCompleted: false } && _connection!.IsCancellationRequested))
                throw new InvalidOperationException("The connection changed during transport pre-flight.");
            originalFingerprint = _activeConnection?.Fingerprint;
            restorePcAudio = _pcSender is not null;
            pcAudioTone = _pcSender?.SyntheticTone ?? false;
            restorePcMic = _pcMicSender is not null;
            pcMicTone = _pcMicSender?.SyntheticTone ?? false;
            audioStopEpoch = _pcAudioStopEpoch;
            micStopEpoch = _pcMicStopEpoch;
            disconnect = DisconnectAsync();
        }
        await disconnect.ConfigureAwait(false);
        await (nextKind switch
        {
            TransportKind.UsbAdb => ConnectAdbAsync(address, autoAcceptSas, ct),
            TransportKind.BtRfcomm => ConnectBluetoothAsync(address, autoAcceptSas, ct),
            TransportKind.UsbRndis => ConnectAsync(SplitUdpTarget(TransportKind.UsbRndis, address, port, rndisConnectHost),
                autoAcceptSas, null, ct),
            _ => ConnectLanAsync(address, port, autoAcceptSas, ct)
        }).ConfigureAwait(false);
        Connection? restoredConnection;
        bool doRestoreAudio, doRestoreMic;
        lock (_sync)
        {
            restoredConnection = _activeConnection;
            bool samePeer = restoredConnection is not null && originalFingerprint is not null &&
                string.Equals(restoredConnection.Fingerprint, originalFingerprint, StringComparison.Ordinal);
            doRestoreAudio = restorePcAudio && samePeer && _pcAudioStopEpoch == audioStopEpoch;
            doRestoreMic = restorePcMic && samePeer && _pcMicStopEpoch == micStopEpoch;
        }
        await Task.WhenAll(
            doRestoreAudio ? StartPcSenderAsync(mic: false, pcAudioTone, ct, restoredConnection, audioStopEpoch) : Task.CompletedTask,
            doRestoreMic ? StartPcSenderAsync(mic: true, pcMicTone, ct, restoredConnection, micStopEpoch) : Task.CompletedTask).ConfigureAwait(false);
    }

    private static string FormatLocator(TransportKind kind, string address, int port) => kind switch
    {
        TransportKind.UsbAdb => $"adb:{address}",
        TransportKind.BtRfcomm => $"bt:{NormalizeBtAddress(address)}",
        TransportKind.LanUdp => $"lan:{address.ToLowerInvariant()}:{port}",
        TransportKind.UsbRndis => $"rndis:{address.ToLowerInvariant()}:{port}",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string NormalizeBtAddress(string address) =>
        BluetoothRfcommTransport.TryParseAddress(address, out ulong parsed)
            ? BluetoothRfcommTransport.FormatAddress(parsed).ToLowerInvariant()
            : throw new ArgumentException("Invalid Bluetooth MAC address.", nameof(address));

    private static Target SplitUdpTarget(TransportKind kind, string host, int port, string? connectHost = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        string dialHost = connectHost ?? host;
        return new Target(FormatLocator(kind, host, port), kind,
            async token => await LanSplitTransport.ConnectAsync(dialHost, port, token,
                requireRndis: kind == TransportKind.UsbRndis).ConfigureAwait(false));
    }

    public bool HasSavedPairing(TransportKind kind, string address, int port = 49160)
    {
        if (string.IsNullOrWhiteSpace(address) || kind != TransportKind.BtRfcomm && port is < 1 or > 65535)
            return false;
        lock (_sync)
        {
            if (_disposed) return false;
        }
        try { return _identity.PinFor(FormatLocator(kind, address.Trim(), port)) is not null; }
        catch { return false; }
    }

    private async Task ConnectAsync(Target target, bool autoAcceptSas, QrAttempt? qr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateAutoSas(autoAcceptSas);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is { IsCompleted: false })
                throw new InvalidOperationException("A connection is already active.");
            _connection?.Dispose();
            _connection = new CancellationTokenSource();
            CancellationToken lifetime = _connection.Token;
            _locator = target.Locator;
            _run = run = Task.Run(() => SuperviseAsync(target, autoAcceptSas, qr, ready, lifetime));
        }
        try { await ready.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await DisconnectAsync(run).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await run.ConfigureAwait(false);
            throw;
        }
    }

    private void ValidateAutoSas(bool autoAcceptSas)
    {
        if (autoAcceptSas && !_identity.IsEphemeral)
            throw new InvalidOperationException("Automatic SAS acceptance requires an in-memory ephemeral test session.");
    }

    public void ConfirmSas(bool accept)
    {
        lock (_sync)
            _sas?.TrySetResult(accept);
    }

    public async Task SetOutputEndpointAsync(string? endpointId)
    {
        Task selection;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_silentSink)
                return;
            _renderer ??= new WasapiRenderer(_pump, status => Volatile.Write(ref _endpoint, status));
            selection = _renderer.SelectAsync(endpointId);
        }
        await selection.ConfigureAwait(false);
        PublishEndpoint();
        await ReconcilePcSpeakerMute().ConfigureAwait(false);
    }

    public Task UpdateReceiverConfigAsync(MwReceiverConfig cfg) => Task.Run(() =>
    {
        if (_receiver.UpdateConfig(cfg) != MwStatus.Ok)
            throw new ArgumentException("Invalid receiver configuration.", nameof(cfg));
    });

    public void SetLocalMuted(bool muted)
    {
        lock (_sync)
        {
            _pump.Muted = muted;
            Publish(s => s with { LocalMuted = muted });
            _ = ReconcilePcSpeakerMute();
        }
    }

    public void SetLocalVolume(float gain, bool persist = false) => SetReceiverVolume(gain, persist, mic: false);

    public Task DisconnectAsync() => DisconnectAsync(null);

    private async Task DisconnectAsync(Task? expectedRun)
    {
        Task? run;
        lock (_sync)
        {
            run = _run;
            if (expectedRun is not null && expectedRun != run)
                return;
            _connection?.Cancel();
            _sas?.TrySetCanceled();
        }
        if (run is not null)
            await run.ConfigureAwait(false);
        else
            Publish(s => s with { LinkState = LinkState.Disconnected, StatusMessage = "Disconnected" });
    }

    public async Task RevokePairingAsync()
    {
        string? locator;
        lock (_sync) locator = _locator;
        await DisconnectAsync().ConfigureAwait(false);
        if (locator is not null)
            _identity.Revoke(locator);
        Publish(s => s with { PairingState = PairingState.Revoked, StatusMessage = "Pairing revoked" });
    }

    public async Task RevokePairingAsync(TransportKind kind, string address, int port = 49160)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (kind != TransportKind.BtRfcomm)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        }
        string targetLocator = FormatLocator(kind, address.Trim(), port);
        bool matchesActive;
        lock (_sync) matchesActive = string.Equals(_locator, targetLocator, StringComparison.OrdinalIgnoreCase);
        if (matchesActive)
            await DisconnectAsync().ConfigureAwait(false);
        _identity.Revoke(targetLocator);
        Publish(s => s with { PairingState = PairingState.Revoked, StatusMessage = "Pairing revoked" });
    }

    private async Task SuperviseAsync(Target target, bool autoAcceptSas, QrAttempt? qr,
        TaskCompletionSource ready, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            if (!_silentSink)
            {
                Task? setup = null;
                lock (_sync)
                {
                    if (_renderer is null)
                    {
                        _renderer = new WasapiRenderer(_pump, status => Volatile.Write(ref _endpoint, status));
                        setup = _renderer.SelectAsync(null);
                    }
                }
                if (setup is not null)
                    await setup.WaitAsync(ct).ConfigureAwait(false);
                PublishEndpoint();
            }

            int retries = 0;
            bool firstAttempt = true;
            int[] delays = [500, 1000, 2000, 4000, 5000, 5000];
            while (true)
            {
                QrAttempt? attemptQr = firstAttempt ? qr : null;
                firstAttempt = false;
                try
                {
                    await RunConnectionAsync(target, autoAcceptSas, attemptQr, ready, () => retries = 0, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not PairingException && ready.Task.IsCompletedSuccessfully &&
                    !ct.IsCancellationRequested && (ex is IOException or System.Net.Sockets.SocketException or TimeoutException))
                {
                    if (retries >= delays.Length)
                        throw;
                    Publish(s => s with { LinkState = LinkState.Reconnecting,
                        PhoneMedia = s.PeerCaptureState == PeerCaptureAuthState.RevokedBySystem ?
                            StreamFlowState.WaitingAuth : StreamFlowState.Off,
                        PeerCaptureState = s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent ?
                            PeerCaptureAuthState.NotRequested : s.PeerCaptureState,
                        StatusMessage = $"连接中断，正在重连 ({retries + 1}/{delays.Length})：{ex.Message}" });
                    await Task.Delay(delays[retries++], ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally
        {
            _pump.Active = false;
            _pump.ClearPeaks();
            Publish(s => s with
            {
                LinkState = LinkState.Disconnected, PhoneMedia = StreamFlowState.Off, SasCode = null,
                PhoneMic = StreamFlowState.Off,
                PeerCaptureState = s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent ?
                    PeerCaptureAuthState.NotRequested : s.PeerCaptureState,
                PairingState = s.PairingState == PairingState.PairingPending ? PairingState.Unpaired : s.PairingState,
                ConnectedDevice = null, StatusMessage = failure?.Message ?? "Disconnected"
            });
            if (failure is not null)
                ready.TrySetException(failure);
            else
                ready.TrySetCanceled(ct);
        }
    }

    private async Task<bool> ConfirmAsync(string code, bool autoAccept, CancellationToken ct)
    {
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _sas = response;
            Publish(s => s with { SasCode = code, PairingState = PairingState.PairingPending,
                StatusMessage = "Confirm that the phone shows the same SAS code" });
        }
        try { return autoAccept || await response.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            lock (_sync)
            {
                _sas = null;
                Publish(s => s with { SasCode = null });
            }
        }
    }

    private void PublishEndpoint()
    {
        lock (_sync)
        {
            var status = Volatile.Read(ref _endpoint);
            bool recovered = status.State != OutputEndpointState.EndpointMissing && _snapshot.PhoneMedia == StreamFlowState.ErrorActionRequired;
            bool endpointChanged = _snapshot.OutputEndpointState != status.State || _snapshot.ActiveOutputEndpoint != status.Endpoint;
            if (!recovered && !endpointChanged)
                return;
            Publish(s => s with
            {
                OutputEndpointState = status.State, ActiveOutputEndpoint = status.Endpoint,
                PhoneMedia = recovered ? StreamFlowState.Off : s.PhoneMedia,
                StatusMessage = recovered ? "输出设备已恢复" : status.Detail ?? s.StatusMessage
            });
            if (endpointChanged)
                _ = ReconcilePcSpeakerMute();
        }
    }

    private void Publish(Func<SessionSnapshot, SessionSnapshot> update)
    {
        lock (_sync)
        {
            var previous = _snapshot;
            _snapshot = update(previous);
            var s = _snapshot;
            _telemetry.Transition("pairing", previous.PairingState, s.PairingState, s.StatusMessage);
            _telemetry.Transition("link", previous.LinkState, s.LinkState, s.StatusMessage);
            _telemetry.Transition("capture_auth", previous.PeerCaptureState, s.PeerCaptureState, s.StatusMessage);
            _telemetry.Transition("stream_flow", previous.PhoneMedia, s.PhoneMedia, s.StatusMessage);
            _telemetry.Transition("output_endpoint", previous.OutputEndpointState, s.OutputEndpointState, s.StatusMessage);
            _telemetry.Transition("pc_system_flow", previous.PcSystem, s.PcSystem, s.StatusMessage);
            _telemetry.Transition("pc_mic_flow", previous.PcMic, s.PcMic, s.StatusMessage);
            _telemetry.Transition("phone_mic_flow", previous.PhoneMic, s.PhoneMic, s.StatusMessage);
            _telemetry.Transition("mic_auth", previous.PeerMicAuthState, s.PeerMicAuthState, s.StatusMessage);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? reconciliation;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            reconciliation = _pcMuteReconciliation;
            ClearQrOffer();
        }
        try { await DisconnectAsync().ConfigureAwait(false); }
        finally
        {
            if (reconciliation is not null)
                await reconciliation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (_pcMuteController is not null)
            {
                _pcMuteController.StateChanged -= OnPcSpeakerMuteChanged;
                _pcMuteController.DefaultRenderEndpointChanged -= OnPcSpeakerMuteChanged;
                _pcMuteController.Dispose();
            }
            _renderer?.Dispose();
            _micRenderer?.Dispose();
            _micReceiver.Dispose();
            _receiver.Dispose();
            _connection?.Dispose();
            lock (_sync)
            {
                try { PersistAudioLevelsLocked(); }
                finally
                {
                    _snapshot = _snapshot with { PcSpeakerMutedByMimiWire = false, PcSourceMuteConflictsWithStream1 = false };
                    _telemetry.Dispose();
                }
            }
        }
    }
}
