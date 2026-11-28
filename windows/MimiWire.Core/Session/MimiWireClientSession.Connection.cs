using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using MimiWire.Core.Audio;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public sealed partial class MimiWireClientSession
{
    private sealed class Connection(MediaTransport transport, HandshakeResult handshake)
    {
        internal readonly FrameCodec Codec = handshake.Codec;
        internal readonly string Fingerprint = handshake.PeerFingerprint;
        internal readonly MediaTransport Transport = transport;
        internal readonly TaskCompletionSource<ConnectedDevice> Hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DatagramBound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentDictionary<ulong, FrameLink> Pings = new();
        internal readonly Channel<Inbound> Inbox = Channel.CreateBounded<Inbound>(new BoundedChannelOptions(256)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        internal long LastPongUs = (long)MonotonicClock.NowUs;
        internal double RttMs = -1;
        internal bool Receiving;
        internal byte Epoch;
        internal FrameType CodecType;
        internal ulong LastAudibleUs;
        internal bool OutputBlocked;

        internal void SendJson<T>(T value)
        {
            byte[] wire = Codec.Encode(FrameType.ControlJson, JsonSerializer.SerializeToUtf8Bytes(value), FrameLink.Stream);
            Enqueue(wire);
        }

        private void Enqueue(byte[] wire)
        {
            if (!Transport.TryEnqueue(wire, ulong.MaxValue, isControl: true))
                throw new IOException("TCP control queue is full or closed.");
        }

        private ValueTask SendAsync(FrameType type, byte[] payload, FrameLink link, CancellationToken ct)
        {
            byte[] wire = Codec.Encode(type, payload, link);
            if (link == FrameLink.Datagram)
                return Transport.SendDatagramAsync(wire, ct);
            Enqueue(wire);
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

    private async Task RunConnectionAsync(Target target, bool autoAcceptSas, byte[]? qrToken,
        TaskCompletionSource ready, Action onConnected, CancellationToken ct)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromSeconds(65));
        MediaTransport? transport = null;
        Connection? connection = null;
        var background = new List<Task>();
        try
        {
            bool resuming = ready.Task.IsCompletedSuccessfully;
            Publish(s => s with
            {
                LinkState = resuming ? LinkState.Reconnecting : LinkState.Connecting,
                TransportKind = target.Kind, SessionId = Guid.NewGuid().ToString("N")[..8],
                ReceiverStats = default, RttMs = null, AuthFailures = 0, ReplaysDropped = 0,
                TxDroppedExpired = 0, TxWriteBlockP99Ms = 0,
                PeerCaptureState = resuming ? s.PeerCaptureState : PeerCaptureAuthState.NotRequested,
                StatusMessage = "Connecting to phone"
            });
            var (deviceId, key) = _identity.Open();
            using var identity = key;
            string? pin = _identity.PinFor(target.Locator);
            if (resuming && pin is null)
                throw new PairingException("The saved pairing was revoked.");
            PairingMode mode = qrToken is not null ? PairingMode.Qr : pin is not null ? PairingMode.PairedResume : PairingMode.Sas;
            transport = await target.Open(setup.Token).ConfigureAwait(false);
            Publish(s => s with
            {
                LinkState = LinkState.Handshaking,
                PairingState = mode == PairingMode.Qr ? PairingState.PairingPending :
                    pin is null ? PairingState.Unpaired : PairingState.Paired,
                StatusMessage = "Verifying phone identity"
            });
            var handshake = await HandshakeClient.ConnectAsync(transport.Stream, identity,
                target.Kind == TransportKind.LanUdp ? TransportMode.LanSplitUdp : TransportMode.StreamMultiplex,
                mode, pin, qrToken ?? Array.Empty<byte>(), (code, token) => ConfirmAsync(code, autoAcceptSas, token),
                setup.Token).ConfigureAwait(false);
            connection = new Connection(transport, handshake);
            transport.OpenDatagram(handshake.ServerUdpPort);
            _receiver.Reset();
            Task io = transport.Run(connection.OnWireAsync);
            Task dsp = PumpAsync(connection, work.Token);
            background.Add(dsp);
            if (_silentSink)
                background.Add(RunSilentSinkAsync(work.Token));
            connection.SendJson(new
            {
                v = 1, op = "hello", device_id = deviceId, device_name = Environment.MachineName, platform = "win11",
                app_ver = "1.0.0", capabilities = new[] { "opus", "pcm16", "red" }
            });
            await AwaitPhaseAsync(connection.Hello.Task, io, dsp, setup.Token).ConfigureAwait(false);
            if (target.Kind == TransportKind.LanUdp)
                await AwaitPhaseAsync(BindUdpAsync(connection, work.Token), io, dsp, setup.Token).ConfigureAwait(false);
            _identity.Pin(target.Locator, connection.Fingerprint);
            ConnectedDevice phone = await connection.Hello.Task.ConfigureAwait(false);
            Publish(s => s with { LinkState = LinkState.Connected, PairingState = PairingState.Paired,
                ConnectedDevice = phone, StatusMessage = $"Connected to {phone.DeviceName}" });
            ready.TrySetResult();
            onConnected();
            Task keepalive = KeepaliveLoopAsync(connection, work.Token);
            background.Add(keepalive);
            var ended = await Task.WhenAny(background.Append(io)).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new IOException("Phone link stopped.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && setup.IsCancellationRequested)
        {
            throw new TimeoutException("Phone handshake timed out.");
        }
        finally
        {
            _pump.Active = false;
            await work.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(background).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try
            {
                if (connection is not null)
                    PublishStats(connection, writeMetrics: false);
            }
            finally
            {
                try
                {
                    if (transport is not null)
                        await transport.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    connection?.Codec.Dispose();
                    _pump.ClearPeaks();
                }
            }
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
                due += 10_000;
            }
        }
    }

    private async Task PumpAsync(Connection connection, CancellationToken ct)
    {
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(4));
        ulong nextStats = MonotonicClock.NowUs;
        ulong nextMetrics = nextStats + 1_000_000;
        do
        {
            int available = connection.Inbox.Reader.Count;
            for (int i = 0; i < available && connection.Inbox.Reader.TryRead(out var inbound); i++)
            {
                if (inbound.Frame.Type == FrameType.ControlJson)
                    HandleControl(connection, inbound.Frame.Payload, inbound.ArrivalUs);
                else if (!connection.Hello.Task.IsCompletedSuccessfully)
                    continue;
                else if (inbound.Frame.Type is FrameType.Ping or FrameType.Pong)
                    await connection.KeepaliveAsync(inbound, ct).ConfigureAwait(false);
                else if (connection.Receiving && inbound.Frame.Header.StreamId == 1 &&
                    inbound.Frame.Header.CfgEpoch == connection.Epoch && inbound.Frame.Type == connection.CodecType)
                    _receiver.Push(inbound.Frame.Header, inbound.Frame.Payload, inbound.ArrivalUs);
            }
            PublishEndpoint();
            ulong now = MonotonicClock.NowUs;
            if (connection.Receiving)
            {
                if (Volatile.Read(ref _endpoint).State == OutputEndpointState.EndpointMissing)
                    BlockOutput(connection);
                else
                {
                    if (_receiver.Process(now) != MwStatus.Ok)
                        throw new IOException("Native receiver processing failed.");
                    UpdateFlow(connection, now);
                }
            }
            if (now >= nextStats)
            {
                bool emit = connection.Receiving && now >= nextMetrics;
                PublishStats(connection, emit);
                UpdateLinkHealth(connection);
                nextStats = now + 100_000;
                if (now >= nextMetrics)
                    nextMetrics = now + 1_000_000;
            }
        } while (await ticker.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private void PublishStats(Connection connection, bool writeMetrics)
    {
        var stats = _receiver.GetStats();
        var peaks = _pump.Peaks;
        lock (_sync)
        {
            double rtt = Volatile.Read(ref connection.RttMs);
            _snapshot = _snapshot with
            {
                ReceiverStats = stats, RttMs = rtt < 0 ? null : rtt,
                AuthFailures = connection.Codec.AuthFailures, ReplaysDropped = connection.Codec.ReplaysDropped,
                TxDroppedExpired = connection.Transport.Expired, TxWriteBlockP99Ms = connection.Transport.WriteBlockP99Ms,
                PeakL = peaks.Left, PeakR = peaks.Right
            };
            if (writeMetrics)
                _telemetry.Metrics(_snapshot);
        }
    }

    private void UpdateFlow(Connection connection, ulong now)
    {
        var rms = _pump.Rms;
        bool audible = Math.Max(rms.Left, rms.Right) >= 0.0002511886f;
        if (audible)
            connection.LastAudibleUs = now;
        if (!audible && now - connection.LastAudibleUs < 2_000_000)
            return;
        StreamFlowState next = audible ? StreamFlowState.ActiveAudible : StreamFlowState.ActiveSilent;
        Publish(s => s.PhoneMedia == next ? s : s with { PhoneMedia = next,
            StatusMessage = audible ? "Receiving phone media" : "捕获已启动，当前未检测到声音" });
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
            if (op != "hello" || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) ||
                ReadString(json, "platform") != "android" || ReadString(json, "app_ver") is null ||
                !json.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Array)
                throw new PairingException("The first encrypted TCP control message must be a valid phone hello.");
            connection.Hello.TrySetResult(new ConnectedDevice(id, name, connection.Fingerprint));
            return;
        }
        if (op == "error")
        {
            Publish(s => s with { StatusMessage = ReadString(json, "message") ?? "Phone reported an error" });
            return;
        }
        if (ReadInt(json, "stream_id") != 1)
            return;
        switch (op)
        {
            case "stream_start":
                if (ReadInt(json, "sample_rate") == 48000 && ReadInt(json, "channels") == 2 &&
                    ReadInt(json, "frame_ms") is 5 or 10 or 20 && TryConfig(json, out byte epoch, out FrameType codec))
                    StartMedia(connection, epoch, codec, now);
                break;
            case "config_propose":
                if (connection.Receiving && TryConfig(json, out byte nextEpoch, out FrameType nextCodec) &&
                    nextEpoch == (byte)(connection.Epoch + (nextCodec == connection.CodecType ? 0 : 1)))
                {
                    connection.SendJson(new { v = 1, op = "config_ack", stream_id = 1, cfg_epoch = nextEpoch,
                        codec = ReadString(json, "codec") });
                    if (nextEpoch != connection.Epoch)
                        StartMedia(connection, nextEpoch, nextCodec, now);
                }
                break;
            case "stream_state":
                HandleStreamState(connection, ReadString(json, "state"), ReadString(json, "detail"));
                break;
            case "stream_stop":
                string? reason = ReadString(json, "reason");
                if (reason is "auth_revoked" or "lock_screen")
                    HandleStreamState(connection, "waiting_auth", "projection_stopped");
                else
                {
                    StopMedia(connection);
                    Publish(s => s with { PhoneMedia = StreamFlowState.Off, StatusMessage = reason ?? "Phone stopped media" });
                }
                break;
        }
    }

    private void HandleStreamState(Connection connection, string? state, string? detail)
    {
        switch (state)
        {
            case "waiting_auth":
                StopMedia(connection);
                Publish(s => s with { PeerCaptureState = detail == "projection_stopped" ||
                        s.PeerCaptureState == PeerCaptureAuthState.RevokedBySystem ? PeerCaptureAuthState.RevokedBySystem :
                        PeerCaptureAuthState.AwaitingUserConsent, PhoneMedia = StreamFlowState.WaitingAuth,
                    StatusMessage = "等待手机重新授权（手机可能已锁屏或停止共享）" });
                break;
            case "stopped":
                StopMedia(connection);
                Publish(s => s with { PhoneMedia = StreamFlowState.Off,
                    PeerCaptureState = PeerCaptureAuthState.NotRequested, StatusMessage = detail ?? "Phone stopped media" });
                break;
            case "active":
            case "capturing_silent":
                Publish(s => s with { PeerCaptureState = PeerCaptureAuthState.Authorized });
                break;
        }
    }

    private void StartMedia(Connection connection, byte epoch, FrameType codec, ulong now)
    {
        if (connection.Receiving && connection.Epoch == epoch && connection.CodecType == codec)
            return;
        _receiver.Reset();
        connection.Epoch = epoch;
        connection.CodecType = codec;
        connection.LastAudibleUs = now;
        connection.OutputBlocked = false;
        connection.Receiving = true;
        if (Volatile.Read(ref _endpoint).State == OutputEndpointState.EndpointMissing)
        {
            BlockOutput(connection);
            return;
        }
        _pump.Active = true;
        Publish(s => s with { PhoneMedia = StreamFlowState.Starting, ConfigEpoch = epoch,
            PeerCaptureState = PeerCaptureAuthState.Authorized, StatusMessage = "Starting phone media" });
    }

    private void BlockOutput(Connection connection)
    {
        StopMedia(connection);
        if (!connection.OutputBlocked)
        {
            connection.OutputBlocked = true;
            connection.SendJson(new { v = 1, op = "stream_stop", stream_id = 1, reason = "endpoint_lost" });
        }
        Publish(s => s with { PhoneMedia = StreamFlowState.ErrorActionRequired,
            StatusMessage = "Selected audio output is unavailable" });
    }

    private void StopMedia(Connection connection)
    {
        if (!connection.Receiving)
            return;
        connection.Receiving = false;
        _pump.Active = false;
        _pump.ClearPeaks();
    }

    private static bool TryConfig(JsonElement obj, out byte epoch, out FrameType codec)
    {
        int value = ReadInt(obj, "cfg_epoch");
        epoch = (byte)value;
        codec = ReadString(obj, "codec") switch { "opus" => FrameType.AudioOpus, "pcm16" => FrameType.AudioPcm16, _ => 0 };
        return value is >= 0 and <= 255 && codec != 0;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int result) ? result : -1;
}
