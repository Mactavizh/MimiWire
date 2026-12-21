using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public sealed partial class MimiWireClientSession
{
    internal long? ActiveConnectionId => Volatile.Read(ref _activeConnection)?.Id;

    private sealed class Connection(MediaTransport transport, HandshakeResult handshake, TransportKind kind)
    {
        private static long _nextId;
        internal readonly long Id = Interlocked.Increment(ref _nextId);
        internal readonly FrameCodec Codec = handshake.Codec;
        internal readonly string Fingerprint = handshake.PeerFingerprint;
        internal readonly MediaTransport Transport = transport;
        internal readonly TransportKind Kind = kind;
        internal readonly IncomingAudio Media = new();
        internal readonly IncomingAudio Mic = new();
        private readonly object _controlWrites = new();
        internal readonly TaskCompletionSource<ConnectedDevice> Hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DatagramBound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentDictionary<ulong, FrameLink> Pings = new();
        internal readonly Channel<Inbound> Inbox = Channel.CreateBounded<Inbound>(new BoundedChannelOptions(256)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        internal long LastPongUs = (long)MonotonicClock.NowUs;
        internal double RttMs = -1;
        internal AudioStreamConfig? LastPcConfig;
        internal AudioStreamConfig? LastPcMicConfig;

        internal void SendJson<T>(T value)
        {
            if (!TrySendJson(value))
                throw new IOException("TCP control queue is full or closed.");
        }

        internal Task SendJsonWritten<T>(T value)
        {
            var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!TrySendJson(value, written))
                throw new IOException("TCP control queue is full or closed.");
            return written.Task;
        }

        internal bool TrySendJson<T>(T value, TaskCompletionSource? written = null)
        {
            lock (_controlWrites)
            {
                byte[] wire = Codec.Encode(FrameType.ControlJson, JsonSerializer.SerializeToUtf8Bytes(value), FrameLink.Stream);
                return Transport.TryEnqueue(wire, ulong.MaxValue, isControl: true, written);
            }
        }

        private void Enqueue(byte[] wire)
        {
            if (!Transport.TryEnqueue(wire, ulong.MaxValue, isControl: true))
                throw new IOException("TCP control queue is full or closed.");
        }

        private ValueTask SendAsync(FrameType type, byte[] payload, FrameLink link, CancellationToken ct)
        {
            if (link == FrameLink.Datagram)
                return Transport.SendDatagramAsync(Codec.Encode(type, payload, link), ct);
            lock (_controlWrites)
                Enqueue(Codec.Encode(type, payload, link));
            return ValueTask.CompletedTask;
        }

        internal ValueTask PingAsync(CancellationToken ct)
        {
            ulong now = MonotonicClock.NowUs;
            FrameLink link = Transport.KeepaliveLink;
            Pings[now] = link;
            foreach ((ulong sent, _) in Pings)
                if (now - sent > 5_000_000)
                    Pings.TryRemove(sent, out _);
            byte[] payload = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(payload, now);
            return SendAsync(FrameType.Ping, payload, link, ct);
        }

        internal ValueTask OnWireAsync(FrameLink link, byte[] wire, CancellationToken ct)
        {
            if (Codec.Open(wire, link, out var decoded) != FrameResult.Accept)
                return ValueTask.CompletedTask;
            var frame = decoded!;
            ulong arrival = MonotonicClock.NowUs;
            if ((link == FrameLink.Datagram && frame.Type == FrameType.ControlJson) ||
                (frame.Header.StreamId != 0 && link != Transport.KeepaliveLink))
                return ValueTask.CompletedTask;
            if (frame.Type is FrameType.Ping or FrameType.Pong)
                return Hello.Task.IsCompletedSuccessfully ? KeepaliveAsync(new Inbound(frame, link, arrival), ct) :
                    ValueTask.CompletedTask;
            if (frame.Header.StreamId != 0)
            {
                Inbox.Writer.TryWrite(new Inbound(frame, link, arrival));
                return ValueTask.CompletedTask;
            }
            return Inbox.Writer.WriteAsync(new Inbound(frame, link, arrival), ct);
        }

        internal ValueTask KeepaliveAsync(Inbound inbound, CancellationToken ct)
        {
            ulong sent = BinaryPrimitives.ReadUInt64LittleEndian(inbound.Frame.Payload);
            if (inbound.Frame.Type == FrameType.Ping)
            {
                var payload = new byte[16];
                BinaryPrimitives.WriteUInt64LittleEndian(payload, sent);
                BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8), inbound.ArrivalUs);
                return SendAsync(FrameType.Pong, payload, inbound.Link, ct);
            }
            if (Pings.TryRemove(sent, out FrameLink link) && link == inbound.Link && inbound.ArrivalUs >= sent)
            {
                Volatile.Write(ref RttMs, (inbound.ArrivalUs - sent) / 1000d);
                Volatile.Write(ref LastPongUs, (long)inbound.ArrivalUs);
                if (link == FrameLink.Datagram)
                    DatagramBound.TrySetResult();
            }
            return ValueTask.CompletedTask;
        }
    }

    private async Task RunConnectionAsync(Target target, bool autoAcceptSas, QrAttempt? qr,
        TaskCompletionSource ready, Action onConnected, CancellationToken ct)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var setupTimeout = TimeSpan.FromSeconds(65);
        using var timeout = new CancellationTokenSource(setupTimeout, _setupTimeProvider);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct, qr?.Invalidated ?? CancellationToken.None, timeout.Token);
        MediaTransport? transport = null;
        Connection? connection = null;
        var background = new List<Task>();
        try
        {
            bool resuming = ready.Task.IsCompletedSuccessfully;
            bool udp = target.Kind is TransportKind.LanUdp or TransportKind.UsbRndis;
            Publish(s => s with
            {
                LinkState = resuming ? LinkState.Reconnecting : LinkState.Connecting,
                PairingState = PairingState.Unpaired,
                TransportKind = target.Kind, SessionId = Guid.NewGuid().ToString("N")[..8],
                ReceiverStats = default, MicReceiverStats = default, RttMs = null, AuthFailures = 0, ReplaysDropped = 0,
                TxDroppedExpired = 0, TxWriteBlockP99Ms = 0,
                PeerCaptureState = resuming ? s.PeerCaptureState : PeerCaptureAuthState.NotRequested,
                PeerMicAuthState = PeerCaptureAuthState.NotGranted,
                StatusMessage = resuming ? s.StatusMessage : "Connecting to phone"
            });
            var (deviceId, key) = _identity.Open();
            using var identity = key;
            string? pin = _identity.PinFor(target.Locator);
            if (resuming && pin is null)
                throw new PairingException("The saved pairing was revoked.", PairingFailure.InvalidPairing);
            PairingMode mode = qr is not null ? PairingMode.Qr : pin is not null ? PairingMode.PairedResume : PairingMode.Sas;
            transport = await target.Open(setup.Token).ConfigureAwait(false);
            Publish(s => s with
            {
                LinkState = LinkState.Handshaking,
                PairingState = mode == PairingMode.PairedResume ? s.PairingState : PairingState.PairingPending,
                StatusMessage = resuming ? s.StatusMessage : "Verifying phone identity"
            });
            var handshake = await HandshakeClient.ConnectAsync(transport.Stream, identity,
                udp ? TransportMode.LanSplitUdp : TransportMode.StreamMultiplex,
                mode, pin, qr?.Secret ?? Array.Empty<byte>(), (code, token) => ConfirmAsync(code, autoAcceptSas, timeout, token),
                setup.Token).ConfigureAwait(false);
            if (mode == PairingMode.Sas)
                timeout.CancelAfter(setupTimeout);
            connection = new Connection(transport, handshake, target.Kind);
            transport.OpenDatagram(handshake.ServerUdpPort);
            Task io = transport.Run(connection.OnWireAsync);
            Task dsp = PumpAsync(connection, work.Token);
            background.Add(dsp);
            if (_silentSink)
                background.Add(RunSilentSinkAsync(work.Token));
            connection.SendJson(new
            {
                v = 1, op = "hello", device_id = deviceId, device_name = Environment.MachineName, platform = "win11",
                app_ver = "2.0.1", capabilities = new[] { "opus", "pcm16", "red", "bt_rfcomm" }
            });
            await AwaitPhaseAsync(connection.Hello.Task, io, dsp, setup.Token).ConfigureAwait(false);
            if (udp)
                await AwaitPhaseAsync(BindUdpAsync(connection, setup.Token), io, dsp, setup.Token).ConfigureAwait(false);
            ConnectedDevice phone = await connection.Hello.Task.ConfigureAwait(false);
            lock (_sync)
            {
                setup.Token.ThrowIfCancellationRequested();
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                if (qr is not null && !IsQrCurrent(qr.Offer))
                    throw new PairingException("The PC QR offer expired or was replaced.", PairingFailure.QrExpired);
                var receiverConfig = AudioPresets.Receiver(_audioSettings, target.Kind);
                if (_receiver.UpdateConfig(receiverConfig) != MwStatus.Ok ||
                    _micReceiver.UpdateConfig(receiverConfig) != MwStatus.Ok)
                    throw new InvalidOperationException("The audio receiver rejected this profile.");
                _receiver.Reset();
                _micReceiver.Reset();
                var name = _identity.Pin(target.Locator, connection.Fingerprint, phone.DeviceName, target.Kind);
                phone = phone with { DeviceName = name ?? "" };
                if (qr is not null)
                    ClearQrOffer();
                _activeConnection = connection;
                Publish(s => s with { LinkState = LinkState.Connected, PairingState = PairingState.Paired,
                    ConnectedDevice = phone, StatusMessage = $"Connected to {phone.DeviceName}" });
                connection.Confirmed.TrySetResult();
            }
            ready.TrySetResult();
            onConnected();
            Task keepalive = KeepaliveLoopAsync(connection, work.Token);
            background.Add(keepalive);
            var ended = await Task.WhenAny(background.Append(io)).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new IOException("Phone link stopped.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && qr?.Invalidated.IsCancellationRequested == true)
        {
            throw new PairingException("The PC QR offer expired, was cancelled or was replaced.", PairingFailure.QrExpired);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && setup.IsCancellationRequested)
        {
            throw new TimeoutException("Phone handshake timed out.");
        }
        finally
        {
            // Every exit already has a connection error or cancellation to propagate.
            // Keep cleanup independent so a secondary failure cannot replace it or skip disposal.
            static void Cleanup(Action action)
            {
                try { action(); }
                catch (Exception) { }
            }

            lock (_sync)
            {
                if (ReferenceEquals(_activeConnection, connection))
                    _activeConnection = null;
                Cleanup(() => background.Add(StopPcAudioLocked(null)));
                Cleanup(() => background.Add(StopPcMicLocked(null)));
                _pump.Active = false;
                if (connection is not null)
                {
                    connection.Mic.Requested = false;
                    Cleanup(() => StopIncoming(connection.Mic, _micPump));
                }
                Cleanup(() => Publish(s => s with { PhoneMic = StreamFlowState.Off, PhoneMicConfig = null, PhoneMediaConfig = null, PhoneMicProcessing = null,
                    S1ConfigConfirmation = RemoteConfigConfirmation.NotRequired, S3ConfigConfirmation = RemoteConfigConfirmation.NotRequired }));
                Cleanup(() => background.Add(ReconcilePcSpeakerMute()));
            }
            await work.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.WhenAll(background).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connection is not null)
                Cleanup(() => PublishStats(connection, writeMetrics: false));
            if (transport is not null)
            {
                try { await transport.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
            }
            Cleanup(() => connection?.Codec.Dispose());
            Cleanup(_pump.ClearPeaks);
        }
    }

    private static async Task AwaitPhaseAsync(Task phase, Task io, Task dsp, CancellationToken ct)
    {
        await (await Task.WhenAny(phase, io, dsp).WaitAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
        if (!phase.IsCompletedSuccessfully)
            throw new IOException("Phone link closed during startup.");
    }

    private static async Task BindUdpAsync(Connection connection, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            await connection.PingAsync(ct).ConfigureAwait(false);
            try
            {
                await connection.DatagramBound.Task.WaitAsync(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException) { }
        }
        throw new TimeoutException("The phone did not acknowledge LAN UDP binding.");
    }

    private static async Task KeepaliveLoopAsync(Connection connection, CancellationToken ct)
    {
        using var ticker = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            if ((long)MonotonicClock.NowUs - Volatile.Read(ref connection.LastPongUs) > 5_000_000)
                throw new TimeoutException("The phone stopped answering keepalive pings.");
            await connection.PingAsync(ct).ConfigureAwait(false);
        } while (await ticker.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private async Task RunSilentSinkAsync(CancellationToken ct)
    {
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        var block = new float[960];
        ulong start = MonotonicClock.NowUs;
        ulong due = start + 10_000;
        while (await ticker.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            ulong now = MonotonicClock.NowUs;
            while (due <= now)
            {
                _pump.Fill(block, (due - start) * 48 / 1000, due);
                _micPump.Fill(block, (due - start) * 48 / 1000, due);
                due += 10_000;
            }
        }
    }

    [LibraryImport("winmm.dll")]
    private static partial uint timeBeginPeriod(uint uPeriod);

    [LibraryImport("winmm.dll")]
    private static partial uint timeEndPeriod(uint uPeriod);

    private async Task PumpAsync(Connection connection, CancellationToken ct)
    {
        bool hiRes = timeBeginPeriod(1) == 0;
        try
        {
            using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(4));
            ulong nextStats = MonotonicClock.NowUs;
            ulong nextMetrics = nextStats + 1_000_000;
            do
            {
                int available = connection.Inbox.Reader.Count;
                for (int i = 0; i < available && connection.Inbox.Reader.TryRead(out var inbound); i++)
                {
                    lock (_sync)
                    {
                        if (inbound.Frame.Type == FrameType.ControlJson)
                            HandleControl(connection, inbound.Frame.Payload, inbound.ArrivalUs);
                        else if (connection.Confirmed.Task.IsCompletedSuccessfully)
                            PushAudio(connection, inbound);
                    }
                    if (connection.Hello.Task.IsCompletedSuccessfully)
                        await connection.Confirmed.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                PublishEndpoint();
                ulong now = MonotonicClock.NowUs;
                lock (_sync)
                {
                    PublishMicEndpointRecovery();
                    if (ReferenceEquals(_activeConnection, connection))
                    {
                        PumpPcAudio(_pcSender, connection, now);
                        PumpPcAudio(_pcMicSender, connection, now);
                        ProcessIncomingAudio(connection, now);
                    }
                }
                if (now >= nextStats)
                {
                    bool emit = now >= nextMetrics;
                    PublishStats(connection, emit);
                    UpdateLinkHealth(connection);
                    nextStats = now + 100_000;
                    if (now >= nextMetrics)
                        nextMetrics = now + 1_000_000;
                }
            } while (await ticker.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            if (hiRes) _ = timeEndPeriod(1);
        }
    }

    private void PublishStats(Connection connection, bool writeMetrics)
    {
        var stats = _receiver.GetStats();
        var peaks = _pump.Peaks;
        var micStats = _micReceiver.GetStats();
        var micPeaks = _micPump.Peaks;
        lock (_sync)
        {
            double rtt = Volatile.Read(ref connection.RttMs);
            _snapshot = _snapshot with
            {
                ReceiverStats = stats, RttMs = rtt < 0 ? null : rtt,
                AuthFailures = connection.Codec.AuthFailures, ReplaysDropped = connection.Codec.ReplaysDropped,
                TxDroppedExpired = connection.Transport.Expired, TxWriteBlockP99Ms = connection.Transport.WriteBlockP99Ms,
                PeakL = peaks.Left, PeakR = peaks.Right, MicReceiverStats = micStats,
                MicPeakL = micPeaks.Left, MicPeakR = micPeaks.Right,
                PcPeakL = _pcSender?.Capture.PeakL ?? 0, PcPeakR = _pcSender?.Capture.PeakR ?? 0,
                PcMicPeakL = _pcMicSender?.Capture.PeakL ?? 0, PcMicPeakR = _pcMicSender?.Capture.PeakR ?? 0
            };
            if (writeMetrics)
                _telemetry.Metrics(_snapshot);
        }
    }

    private void UpdateLinkHealth(Connection connection)
    {
        var stats = _receiver.GetStats();
        ulong lost = stats.RxLostPackets;
        ulong total = stats.RxPackets + lost;
        bool degraded = connection.Transport.Backpressured || (total >= 100 && lost / (double)total > .05);
        Publish(s => s.LinkState switch
        {
            LinkState.Connected when degraded => s with { LinkState = LinkState.Degraded, StatusMessage = "Packet loss or backpressure" },
            LinkState.Degraded when !degraded => s with { LinkState = LinkState.Connected, StatusMessage = "Link recovered" },
            _ => s
        });
    }

    private void HandleControl(Connection connection, byte[] bytes, ulong now)
    {
        using var doc = JsonDocument.Parse(bytes);
        var json = doc.RootElement;
        string op = ReadString(json, "op")!;
        if (!connection.Hello.Task.IsCompletedSuccessfully)
        {
            string? id = ReadString(json, "device_id");
            string? name = ReadString(json, "device_name");
            if (op != "hello" || string.IsNullOrWhiteSpace(id) || name is null ||
                ReadString(json, "platform") != "android" || ReadString(json, "app_ver") is null ||
                !json.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Array)
                throw new PairingException("The first encrypted stream control message must be a valid phone hello.");
            connection.Hello.TrySetResult(new ConnectedDevice(id, name, connection.Fingerprint));
            return;
        }
        int streamId = ReadInt(json, "stream_id");
        if (op == "error")
        {
            if (streamId is 1 or 3 && ReadString(json, "code") is "unsupported_config" or "config_unavailable")
            {
                bool isMic = streamId == 3;
                var receiverStream = isMic ? connection.Mic : connection.Media;
                if (receiverStream.SentPresetProposal is not null)
                {
                    receiverStream.SentPresetProposal = null;
                    PublishConfirmation(isMic, receiverStream.PendingPresetProposal is null
                        ? RemoteConfigConfirmation.Rejected : RemoteConfigConfirmation.Pending);
                    TrySendPresetProposal(connection, isMic, receiverStream);
                }
            }
            Publish(s => s with { StatusMessage = ReadString(json, "message") ?? "Phone reported an error" });
            return;
        }
        if (streamId is 2 or 4)
        {
            bool pcMic = streamId == 4;
            if (op == "stream_stop")
                StopPcSenderLocked(pcMic, null);
            else if (op == "config_propose" && PcSender(pcMic) is { Config: not null } sender)
            {
                if (TryReadConfig(json, connection.Kind, out var requested))
                    ConfigurePcAudio(sender, requested);
                else
                    ReportConfigError(connection, streamId);
            }
            return;
        }
        if (streamId is not (1 or 3))
            return;
        bool mic = streamId == 3;
        var incoming = mic ? connection.Mic : connection.Media;
        var pump = mic ? _micPump : _pump;
        if (mic && incoming.OutputBlocked)
        {
            // Android acknowledges a PC stop with a terminal state. Starts queued before it belong to the old stream.
            if (op == "stream_state" && ReadString(json, "state") == "stopped" ||
                op == "stream_stop" && ReadString(json, "reason") is not ("auth_revoked" or "lock_screen"))
                incoming.OutputBlocked = false;
            return;
        }
        switch (op)
        {
            case "stream_start":
                if (ReadInt(json, "sample_rate") == 48000 && ReadInt(json, "channels") == 2 &&
                    ReadInt(json, "cfg_epoch") is >= 0 and <= 255 &&
                    TryReadConfig(json, connection.Kind, out var start))
                    StartIncoming(connection, mic, start, now);
                break;
            case "config_ack":
                if (incoming.Receiving && incoming.Config is { } current &&
                    ReadInt(json, "cfg_epoch") is >= 0 and <= 255 &&
                    TryReadConfig(json, connection.Kind, out var acknowledged) &&
                    acknowledged.ConfigEpoch == WithNextEpoch(acknowledged, current).ConfigEpoch)
                {
                    if (acknowledged.ConfigEpoch != current.ConfigEpoch)
                        (mic ? _micReceiver : _receiver).Reset();
                    incoming.Config = acknowledged;
                    Publish(s => mic ? s with { PhoneMicConfig = acknowledged } :
                        s with { PhoneMediaConfig = acknowledged, ConfigEpoch = acknowledged.ConfigEpoch });
                    if (incoming.SentPresetProposal is { } sent && (sent with { ConfigEpoch = acknowledged.ConfigEpoch }) == acknowledged)
                    {
                        incoming.SentPresetProposal = null;
                        PublishConfirmation(mic, incoming.PendingPresetProposal is null
                            ? RemoteConfigConfirmation.Confirmed : RemoteConfigConfirmation.Pending);
                        TrySendPresetProposal(connection, mic, incoming);
                    }
                }
                break;
            case "stream_state":
                HandleStreamState(connection, mic, ReadString(json, "state"), ReadString(json, "detail"));
                break;
            case "stream_stop":
                string? reason = ReadString(json, "reason");
                if (reason is "auth_revoked" or "lock_screen")
                    HandleStreamState(connection, mic, "waiting_auth", mic ? "mic_permission_denied" : "projection_stopped");
                else
                {
                    StopIncoming(incoming, pump);
                    incoming.Requested = false;
                    Publish(s => mic ? s with { PhoneMic = StreamFlowState.Off, PhoneMicConfig = null, PhoneMicProcessing = null,
                        S3ConfigConfirmation = RemoteConfigConfirmation.NotRequired } :
                        s with { PhoneMedia = s.S1EndpointLost is { FellBackToSystemDefault: false } &&
                            s.PhoneMedia == StreamFlowState.ErrorActionRequired ? s.PhoneMedia : StreamFlowState.Off,
                            PhoneMediaConfig = null, S1ConfigConfirmation = RemoteConfigConfirmation.NotRequired,
                            StatusMessage = reason ?? "Phone stopped media" });
                }
                break;
        }
    }

    private void HandleStreamState(Connection connection, bool mic, string? state, string? detail)
    {
        var incoming = mic ? connection.Mic : connection.Media;
        var pump = mic ? _micPump : _pump;
        switch (state)
        {
            case "waiting_auth":
                StopIncoming(incoming, pump);
                Publish(s => mic ? s with
                {
                    PeerMicAuthState = detail == "mic_permission_denied_permanent" ?
                        PeerCaptureAuthState.DeniedPermanent : PeerCaptureAuthState.NotGranted,
                    PhoneMic = StreamFlowState.WaitingAuth, PhoneMicConfig = null,
                    S3ConfigConfirmation = RemoteConfigConfirmation.NotRequired
                } : s with
                {
                    PeerCaptureState = detail == "projection_stopped" ||
                        s.PeerCaptureState == PeerCaptureAuthState.RevokedBySystem ? PeerCaptureAuthState.RevokedBySystem :
                        PeerCaptureAuthState.AwaitingUserConsent, PhoneMedia = StreamFlowState.WaitingAuth,
                    PhoneMediaConfig = null, StatusMessage = "等待手机重新授权（手机可能已锁屏或停止共享）",
                    S1ConfigConfirmation = RemoteConfigConfirmation.NotRequired
                });
                break;
            case "stopped":
                StopIncoming(incoming, pump);
                incoming.Requested = false;
                Publish(s => mic ? s with { PhoneMic = StreamFlowState.Off, PhoneMicConfig = null, PhoneMicProcessing = null,
                    S3ConfigConfirmation = RemoteConfigConfirmation.NotRequired } :
                    s with { PhoneMedia = s.S1EndpointLost is { FellBackToSystemDefault: false } &&
                        s.PhoneMedia == StreamFlowState.ErrorActionRequired ? s.PhoneMedia : StreamFlowState.Off,
                        PhoneMediaConfig = null, S1ConfigConfirmation = RemoteConfigConfirmation.NotRequired,
                        PeerCaptureState = PeerCaptureAuthState.NotRequested,
                        StatusMessage = detail ?? "Phone stopped media" });
                break;
            case "active":
            case "capturing_silent":
                Publish(s => mic ? s with { PeerMicAuthState = PeerCaptureAuthState.Granted } :
                    s with { PeerCaptureState = detail == "root_submix" ?
                        PeerCaptureAuthState.AuthorizedPersistent : PeerCaptureAuthState.Authorized });
                break;
        }
    }

    private void StartIncoming(Connection connection, bool mic, AudioStreamConfig config, ulong now)
    {
        var incoming = mic ? connection.Mic : connection.Media;
        if (incoming.Receiving && incoming.Config == config)
            return;
        (mic ? _micReceiver : _receiver).Reset();
        incoming.Config = config;
        incoming.LastAudibleUs = now;
        incoming.OutputBlocked = false;
        incoming.Receiving = true;
        if (mic ? !MicReady() : S1OutputUnavailable())
        {
            if (mic)
                BlockMic(connection);
            else
                BlockOutput(connection);
            return;
        }
        if (mic)
            _micPump.Active = true;
        else
        {
            _pump.Active = true;
            _ = ReconcilePcSpeakerMute();
        }
        Publish(s => mic ? s with
        {
            PhoneMic = StreamFlowState.Starting, PhoneMicConfig = config, PeerMicAuthState = PeerCaptureAuthState.Granted,
            S3ConfigConfirmation = RemoteConfigConfirmation.NotRequired
        } : s with
        {
            PhoneMedia = StreamFlowState.Starting, PhoneMediaConfig = config, ConfigEpoch = config.ConfigEpoch,
            S1EndpointLost = s.S1EndpointLost is { FellBackToSystemDefault: true } ? s.S1EndpointLost : null,
            S1ConfigConfirmation = RemoteConfigConfirmation.NotRequired,
            PeerCaptureState = s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent
                ? s.PeerCaptureState : PeerCaptureAuthState.Authorized, StatusMessage = "Starting phone media"
        });
        incoming.PendingPresetProposal = null;
        incoming.SentPresetProposal = null;
        var desired = incoming.PresetOnOpen;
        incoming.PresetOnOpen = null;
        if (desired is not null && (desired with { ConfigEpoch = config.ConfigEpoch }) != config)
            QueuePresetProposal(connection, mic, desired);
    }

    private void PushAudio(Connection connection, Inbound inbound)
    {
        byte streamId = inbound.Frame.Header.StreamId;
        if (streamId is not (1 or 3))
            return;
        var incoming = streamId == 3 ? connection.Mic : connection.Media;
        if (incoming.Receiving && incoming.Config is { } config &&
            inbound.Frame.Header.CfgEpoch == config.ConfigEpoch && inbound.Frame.Type == config.FrameType &&
            (config.RedDepth > 0 || (inbound.Frame.Header.Flags & 0x01) == 0))
            (streamId == 3 ? _micReceiver : _receiver).Push(inbound.Frame.Header, inbound.Frame.Payload, inbound.ArrivalUs);
    }

    private void ProcessIncomingAudio(Connection connection, ulong now)
    {
        if (connection.Media.Receiving)
        {
            TrySendPresetProposal(connection, mic: false, connection.Media);
            if (S1OutputUnavailable())
                BlockOutput(connection);
            else
                ProcessReceiver(connection.Media, _receiver, _pump, mic: false, now);
        }
        if ((connection.Mic.Requested || connection.Mic.Receiving) && _micSelection is null)
        {
            TrySendPresetProposal(connection, mic: true, connection.Mic);
            if (!MicReady())
                BlockMic(connection);
            else if (connection.Mic.Receiving)
                ProcessReceiver(connection.Mic, _micReceiver, _micPump, mic: true, now);
        }
    }

    private bool S1OutputUnavailable() => _s1Selection is not { IsCompleted: false } &&
        Volatile.Read(ref _endpoint).State == OutputEndpointState.EndpointMissing;

    private void ProcessReceiver(IncomingAudio incoming, CoreReceiver receiver, AudioOutputPump pump, bool mic, ulong now)
    {
        if (receiver.Process(now) != MwStatus.Ok)
            throw new IOException("Native receiver processing failed.");
        var rms = pump.Rms;
        var next = DetectAudioFlow(Math.Max(rms.Left, rms.Right), now, ref incoming.LastAudibleUs);
        if (next is { } flow && (mic ? _snapshot.PhoneMic : _snapshot.PhoneMedia) != flow)
            Publish(s => mic ? s with { PhoneMic = flow } : s with { PhoneMedia = flow,
                StatusMessage = flow == StreamFlowState.ActiveAudible ?
                    "Receiving phone media" : "捕获已启动，当前未检测到声音" });
    }

    private void BlockOutput(Connection connection)
    {
        StopIncoming(connection.Media, _pump);
        if (!connection.Media.OutputBlocked)
        {
            connection.Media.OutputBlocked = true;
            if (!connection.TrySendJson(new { v = 1, op = "stream_stop", stream_id = 1, reason = "endpoint_lost" }))
                _connection?.Cancel();
        }
        Publish(s => s with { PhoneMedia = StreamFlowState.ErrorActionRequired, PhoneMediaConfig = null,
            S1EndpointLost = Volatile.Read(ref _endpoint).S1Loss, S1ConfigConfirmation = RemoteConfigConfirmation.NotRequired,
            StatusMessage = "Selected audio output is unavailable" });
    }

    private void StopIncoming(IncomingAudio incoming, AudioOutputPump pump)
    {
        bool receiving = incoming.Receiving;
        incoming.Receiving = false;
        incoming.Config = null;
        incoming.PendingPresetProposal = null;
        incoming.SentPresetProposal = null;
        pump.Active = false;
        pump.ClearPeaks();
        if (receiving && ReferenceEquals(pump, _pump))
            _ = ReconcilePcSpeakerMute();
    }

    private void QueuePresetProposal(Connection connection, bool mic, AudioStreamConfig desired)
    {
        var incoming = mic ? connection.Mic : connection.Media;
        if (!incoming.Receiving)
        {
            incoming.PresetOnOpen = desired;
            return;
        }
        incoming.PendingPresetProposal = incoming.SentPresetProposal == desired ? null : desired;
        PublishConfirmation(mic, RemoteConfigConfirmation.Pending);
        TrySendPresetProposal(connection, mic, incoming);
    }

    private static void TrySendPresetProposal(Connection connection, bool mic, IncomingAudio incoming)
    {
        if (incoming.SentPresetProposal is null && incoming.PendingPresetProposal is { } pending &&
            connection.TrySendJson(pending.Control("config_propose", mic ? 3 : 1)))
        {
            incoming.SentPresetProposal = pending;
            incoming.PendingPresetProposal = null;
        }
    }

    private void PublishConfirmation(bool mic, RemoteConfigConfirmation confirmation) =>
        Publish(s => mic ? s with { S3ConfigConfirmation = confirmation } : s with { S1ConfigConfirmation = confirmation });

    private static bool TryReadConfig(JsonElement json, TransportKind transport, out AudioStreamConfig config)
    {
        config = new AudioStreamConfig(ReadString(json, "codec") ?? "", ReadInt(json, "frame_ms"),
            ReadInt(json, "bitrate_kbps"), ReadInt(json, "red_depth"), ReadString(json, "mode") ?? "",
            unchecked((byte)ReadInt(json, "cfg_epoch")));
        return config.Supports(transport);
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int result) ? result : -1;
}
