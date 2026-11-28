using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private const int LoopbackPacketCount = 200;

    private static async Task CheckLoopbackAsync()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "loopback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string identityPath = Path.Combine(directory, "identity.json");
        string telemetryPath = Path.Combine(directory, "metrics.jsonl");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        CancellationToken ct = timeout.Token;
        var revoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var phoneId = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<MockPhoneResult> phone = RunMockPhoneAsync(listener, phoneId, PairingMode.Sas, revoke.Task, ct);
        try
        {
            await using (var session = new MimiWireClientSession(identityPath, telemetryPath, silentSink: true))
            {
                Task connected = session.ConnectLanAsync("127.0.0.1", port, autoAcceptSas: false, ct);
                SessionSnapshot pending = await WaitSnapshotAsync(session, s => s.SasCode is not null, ct);
                Equal(PairingState.PairingPending, pending.PairingState, "loopback pairing pending");
                Check(pending.SasCode!.Length == 6, "live SAS code");
                session.ConfirmSas(true);
                await connected;
                SessionSnapshot paired = session.GetSnapshot();
                Equal(PairingState.Paired, paired.PairingState, "loopback paired");
                Equal(LinkState.Connected, paired.LinkState, "loopback link connected");
                Equal("Mock XT2125-4", paired.ConnectedDevice?.DeviceName, "loopback device");
                await WaitSnapshotAsync(session, s => s is { PeakL: > .1f, PeakR: > .1f, PhoneMedia: StreamFlowState.ActiveAudible }, ct);
                var played = await WaitSnapshotAsync(session, s => s.ReceiverStats.RxPackets == LoopbackPacketCount, ct);
                Equal(0L, played.AuthFailures + played.ReplaysDropped, "loopback authenticated frames");
                Check(played.RttMs is >= 0, "live RTT from authenticated UDP pong");
                revoke.TrySetResult();
                var waiting = await WaitSnapshotAsync(session, s => s.PeerCaptureState == PeerCaptureAuthState.RevokedBySystem, ct);
                Equal(StreamFlowState.WaitingAuth, waiting.PhoneMedia, "projection revocation stream state");
                Equal(LinkState.Connected, waiting.LinkState, "projection revocation preserves the link");
                await session.DisconnectAsync();
                Equal(LinkState.Disconnected, session.GetSnapshot().LinkState, "clean PC disconnect");
            }
            MockPhoneResult pairedPhone = await phone.WaitAsync(ct);
            Check(pairedPhone.CleanDisconnect, "mock observed EOF");
            using (var json = JsonDocument.Parse(File.ReadAllBytes(identityPath)))
            {
                var identity = json.RootElement;
                Equal(1, Int(identity, "v"), "persistent identity version");
                Equal(ProtocolCrypto.Fingerprint(ProtocolCrypto.ExportPoint(phoneId.ExportParameters(false))),
                    Str(identity.GetProperty("peers"), $"lan:127.0.0.1:{port}"), "persistent peer pin");
            }
            var lines = File.ReadLines(telemetryPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Check(lines.Count(line => Str(line, "event") == "metrics" && UInt(line, "rx_packets") > 0) >= 1,
                "periodic JSONL metrics recorded");
            Check(lines.Any(line => Str(line, "event") == "state_change" && Str(line, "category") == "capture_auth" &&
                Str(line, "to") == "RevokedBySystem"), "capture permission transition recorded");

            phone = RunMockPhoneAsync(listener, phoneId, PairingMode.PairedResume, Task.CompletedTask, ct);
            await using (var session = new MimiWireClientSession(identityPath, telemetryPath, silentSink: true))
            {
                await session.ConnectLanAsync("127.0.0.1", port, autoAcceptSas: false, ct);
                Equal(PairingState.Paired, session.GetSnapshot().PairingState, "persistent identity resumed");
                await session.DisconnectAsync();
            }
            MockPhoneResult resume = await phone.WaitAsync(ct);
            Bytes(pairedPhone.ClientIdentity, resume.ClientIdentity, "resume kept PC identity");
            Check(!pairedPhone.ClientEphemeral.AsSpan().SequenceEqual(resume.ClientEphemeral), "resume reused ephemeral key");
            Check(resume.CleanDisconnect, "resumed link closed cleanly");
            Console.WriteLine("PASS loopback SAS, signed pairing resume, encrypted TCP hello, UDP bind, 200 Opus frames, " +
                "audible PCM, permission loss and clean disconnect");
        }
        finally
        {
            await timeout.CancelAsync();
            await ((Task)phone).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            File.Delete(identityPath);
            File.Delete(telemetryPath);
            Directory.Delete(directory);
        }
    }

    private sealed record MockPhoneResult(byte[] ClientIdentity, byte[] ClientEphemeral, bool CleanDisconnect);

    private static async Task<MockPhoneResult> RunMockPhoneAsync(TcpListener listener, ECDsa identity,
        PairingMode expectedMode, Task permissionRevoked, CancellationToken ct)
    {
        using var socket = await listener.AcceptTcpClientAsync(ct);
        socket.NoDelay = true;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var stream = socket.GetStream();
        byte[] request = await HandshakeClient.ReadMessageAsync(stream, 182, ct);
        Equal(166, request.Length, "mock client HS_CLIENT_HELLO length");
        Bytes([1, 1, (byte)expectedMode, 1], request.AsSpan(0, 4), "mock client HS_CLIENT_HELLO prefix");
        byte[] clientEph = request[36..101];
        byte[] clientId = request[101..166];

        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicEph = ProtocolCrypto.ExportPoint(eph.ExportParameters(false));
        byte[] publicId = ProtocolCrypto.ExportPoint(identity.ExportParameters(false));
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        byte[] transcript = ProtocolCrypto.Transcript(expectedMode, request.AsSpan(4, 32), clientEph, clientId,
            nonce, publicEph, publicId, []);
        byte[] hash = SHA256.HashData(transcript);
        byte[] response = new byte[230];
        response[0] = 2;
        nonce.CopyTo(response, 2);
        publicEph.CopyTo(response, 34);
        publicId.CopyTo(response, 99);
        ProtocolCrypto.Sign(identity, client: false, hash).CopyTo(response, 164);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(228),
            (ushort)((IPEndPoint)udp.Client.LocalEndPoint!).Port);
        await HandshakeClient.WriteMessageAsync(stream, response, ct);
        byte[] finish = await HandshakeClient.ReadMessageAsync(stream, 66, ct);
        Equal(66, finish.Length, "mock HS_CLIENT_FINISH length");
        Bytes([3, 0], finish.AsSpan(0, 2), "mock HS_CLIENT_FINISH prefix");
        Check(ProtocolCrypto.Verify(clientId, client: true, hash, finish.AsSpan(2)), "mock verified signed client finish");
        await HandshakeClient.WriteMessageAsync(stream, new byte[] { 4, 0 }, ct);

        byte[] keys = ProtocolCrypto.KeySchedule(ProtocolCrypto.DeriveSharedSecret(eph, clientEph), hash);
        using var codec = new FrameCodec(keys, WireDirection.PhoneToPc);
        var hello = await HandshakeClient.ReadMessageAsync(stream, 4128, ct);
        Equal(FrameResult.Accept, codec.Open(hello, FrameLink.Stream, out var pc), "mock authenticated PC hello");
        Equal(0U, pc!.Header.Seq, "PC encrypted hello sequence");
        using (var json = JsonDocument.Parse(pc.Payload))
        {
            Equal("hello", Str(json.RootElement, "op"), "PC hello operation");
            Equal("win11", Str(json.RootElement, "platform"), "PC hello platform");
        }

        Task SendControlAsync<T>(T control) => HandshakeClient.WriteMessageAsync(stream,
            codec.Encode(FrameType.ControlJson, JsonSerializer.SerializeToUtf8Bytes(control), FrameLink.Stream), ct);
        await SendControlAsync(new
        {
            v = 1, op = "hello", device_id = "406d42d7-53bb-4641-bfb5-25846e7ccc57", device_name = "Mock XT2125-4",
            platform = "android", app_ver = "1.0.0", capabilities = new[] { "opus", "pcm16", "red" }
        });
        var probe = await udp.ReceiveAsync(ct);
        Equal(FrameResult.Accept, codec.Open(probe.Buffer, FrameLink.Datagram, out var ping), "mock authenticated UDP probe");
        Equal(1U, ping!.Header.Seq, "UDP probe shared the TCP control sequence space");
        Equal(FrameType.Ping, ping.Type, "mock first UDP frame");
        await ReplyPongAsync(udp, codec, probe.RemoteEndPoint, ping, ct);

        if (expectedMode == PairingMode.PairedResume)
            return new MockPhoneResult(clientId, clientEph, await stream.ReadAsync(new byte[1], ct) == 0);

        using var keepalive = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task pong = AnswerPingsAsync(udp, codec, probe.RemoteEndPoint, keepalive.Token);
        try
        {
            await SendControlAsync(new
            {
                v = 1, op = "stream_start", stream_id = 1, cfg_epoch = 1, codec = "opus", sample_rate = 48000,
                channels = 2, frame_ms = 10, bitrate_kbps = 160, red_depth = 1, mode = "audio"
            });
            await SendControlAsync(new { v = 1, op = "stream_state", stream_id = 1, state = "active", detail = "test_tone" });
            await Task.Delay(40, ct);
            await SendOpusAsync(udp, codec, probe.RemoteEndPoint, ct);
            await permissionRevoked.WaitAsync(ct);
            await SendControlAsync(new
            {
                v = 1, op = "stream_state", stream_id = 1, state = "waiting_auth", detail = "projection_stopped"
            });
            return new MockPhoneResult(clientId, clientEph, await stream.ReadAsync(new byte[1], ct) == 0);
        }
        finally
        {
            await keepalive.CancelAsync();
            try { await pong; }
            catch (OperationCanceledException) when (keepalive.IsCancellationRequested) { }
        }
    }

    private static async Task AnswerPingsAsync(UdpClient udp, FrameCodec codec, IPEndPoint client, CancellationToken ct)
    {
        while (true)
        {
            var packet = await udp.ReceiveAsync(ct);
            if (packet.RemoteEndPoint.Equals(client) &&
                codec.Open(packet.Buffer, FrameLink.Datagram, out var decoded) == FrameResult.Accept &&
                decoded!.Type == FrameType.Ping)
                await ReplyPongAsync(udp, codec, client, decoded, ct);
        }
    }

    private static async Task ReplyPongAsync(UdpClient udp, FrameCodec codec, IPEndPoint client, DecodedFrame ping,
        CancellationToken ct)
    {
        var body = new byte[16];
        ping.Payload.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(8), MonotonicClock.NowUs);
        await udp.SendAsync(codec.Encode(FrameType.Pong, body, FrameLink.Datagram), client, ct);
    }

    private static async Task SendOpusAsync(UdpClient udp, FrameCodec codec, IPEndPoint client, CancellationToken ct)
    {
        using var encoder = new CoreEncoder(new(MwCodec.Opus, MwOpusApp.Audio, 10, 160_000, 1, 1, 1));
        var stereo = new float[960];
        var payload = new byte[1200];
        long started = Stopwatch.GetTimestamp();
        for (int packet = 0; packet < LoopbackPacketCount; packet++)
        {
            TimeSpan wait = TimeSpan.FromMilliseconds(packet * 10) - Stopwatch.GetElapsedTime(started);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            long seq = codec.Reserve(1);
            int timestamp = packet * 480;
            for (int i = 0; i < 480; i++)
            {
                stereo[2 * i] = .45f * (float)Math.Sin((i + timestamp) * 2 * Math.PI * 1000 / 48000);
                stereo[2 * i + 1] = .35f * (float)Math.Sin((i + timestamp) * 2 * Math.PI * 375 / 48000);
            }
            Equal(MwStatus.Ok, encoder.Encode(stereo, (ulong)timestamp, (uint)seq, payload, out var header),
                $"mock Opus encode {packet}");
            if (packet == LoopbackPacketCount - 1)
                header = header with { Flags = (byte)(header.Flags | 8) };
            byte[] wire = codec.Seal(header, payload.AsSpan(0, header.PayloadLen), FrameLink.Datagram, seq);
            await udp.SendAsync(wire, client, ct);
        }
    }

    private static async Task<SessionSnapshot> WaitSnapshotAsync(MimiWireClientSession session,
        Func<SessionSnapshot, bool> met, CancellationToken ct)
    {
        SessionSnapshot snapshot = session.GetSnapshot();
        while (!met(snapshot))
        {
            Check(snapshot.LinkState != LinkState.Disconnected, "unexpected loopback close: " + snapshot.StatusMessage);
            await Task.Delay(10, ct);
            snapshot = session.GetSnapshot();
        }
        return snapshot;
    }
}
