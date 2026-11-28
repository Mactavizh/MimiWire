using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Audio;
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
    private readonly JsonlTelemetryWriter _telemetry;
    private readonly bool _silentSink;
    private SessionSnapshot _snapshot = new();
    private WasapiRenderer? _renderer;
    private EndpointStatus _endpoint = new(OutputEndpointState.FollowingDefault, null);
    private Task? _run;
    private CancellationTokenSource? _connection;
    private TaskCompletionSource<bool>? _sas;
    private string? _locator;
    private byte[]? _qrToken;
    private bool _disposed;

    private sealed record Target(string Locator, TransportKind Kind, Func<CancellationToken, Task<MediaTransport>> Open);
    private readonly record struct Inbound(DecodedFrame Frame, FrameLink Link, ulong ArrivalUs);

    public MimiWireClientSession(string? identityPath = null, string? telemetryPath = null, bool silentSink = false)
    {
        _identity = new IdentityStore(identityPath);
        _receiver = new CoreReceiver(MwReceiverConfig.Balanced);
        _pump = new AudioOutputPump(_receiver);
        _silentSink = silentSink;
        try
        {
            _telemetry = new JsonlTelemetryWriter(telemetryPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "logs",
                $"pc-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl"));
        }
        catch
        {
            _receiver.Dispose();
            throw;
        }
        if (silentSink)
            _endpoint = new(OutputEndpointState.Ready, null);
    }

    public SessionSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var peaks = _pump.Peaks;
            var endpoint = Volatile.Read(ref _endpoint);
            return _snapshot with { PeakL = peaks.Left, PeakR = peaks.Right,
                OutputEndpointState = endpoint.State, ActiveOutputEndpoint = endpoint.Endpoint };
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

    public Task ConnectLanAsync(string host, int tcpPort, bool autoAcceptSas, CancellationToken ct) =>
        ConnectAsync(LanTarget(host, tcpPort), autoAcceptSas, null, ct);

    public Task ConnectAdbAsync(string serial, bool autoAcceptSas, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        return ConnectAsync(new Target($"adb:{serial}", TransportKind.UsbAdb,
            async token => await AdbForwardTransport.ConnectAsync(serial, token).ConfigureAwait(false)), autoAcceptSas, null, ct);
    }

    private static Target LanTarget(string host, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        return new Target($"lan:{host.ToLowerInvariant()}:{port}", TransportKind.LanUdp,
            async token => await LanSplitTransport.ConnectAsync(host, port, token).ConfigureAwait(false));
    }

    public string CreateLanQrOffer(IEnumerable<string> ips, int port = 49160) =>
        throw new NotSupportedException("QR pairing is deferred to Phase 2 (mutual-authentication v2 handshake). Use SAS pairing in v0.1.");

    public Task ConnectLanQrAsync(string host, int port, CancellationToken ct) =>
        throw new NotSupportedException("QR pairing is deferred to Phase 2 (mutual-authentication v2 handshake). Use SAS pairing in v0.1.");

    private async Task ConnectAsync(Target target, bool autoAcceptSas, byte[]? qrToken, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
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
            _run = run = Task.Run(() => SuperviseAsync(target, autoAcceptSas, qrToken, ready, lifetime));
        }
        try { await ready.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await DisconnectAsync(run).ConfigureAwait(false);
            throw;
        }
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
    }

    public Task UpdateReceiverConfigAsync(MwReceiverConfig cfg) => Task.Run(() =>
    {
        if (_receiver.UpdateConfig(cfg) != MwStatus.Ok)
            throw new ArgumentException("Invalid receiver configuration.", nameof(cfg));
    });

    public void SetLocalMuted(bool muted)
    {
        _pump.Muted = muted;
        Publish(s => s with { LocalMuted = muted });
    }

    public void SetLocalVolume(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 4)
            throw new ArgumentOutOfRangeException(nameof(gain));
        _pump.Gain = gain;
    }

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

    private async Task SuperviseAsync(Target target, bool autoAcceptSas, byte[]? qrToken,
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
            int[] delays = [500, 1000, 2000, 4000, 5000];
            while (true)
            {
                byte[]? attemptQr = firstAttempt ? qrToken : null;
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
                            StreamFlowState.WaitingAuth : StreamFlowState.Off, StatusMessage = ex.Message });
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
        var status = Volatile.Read(ref _endpoint);
        Publish(s => s.OutputEndpointState == status.State && s.ActiveOutputEndpoint == status.Endpoint ? s :
            s with { OutputEndpointState = status.State, ActiveOutputEndpoint = status.Endpoint,
                StatusMessage = status.Detail ?? s.StatusMessage });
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
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await DisconnectAsync().ConfigureAwait(false);
        _renderer?.Dispose();
        _receiver.Dispose();
        _connection?.Dispose();
        if (Interlocked.Exchange(ref _qrToken, null) is { } token)
            CryptographicOperations.ZeroMemory(token);
        lock (_sync) _telemetry.Dispose();
    }
}
