using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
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
            await CheckPhaseTwoLoopbackAsync(directory, listener, phoneId, ct);
        }
        finally
        {
            await timeout.CancelAsync();
            await ((Task)phone).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            File.Delete(identityPath);
            File.Delete(telemetryPath);
            File.Delete(Path.Combine(directory, "qr-identity.json"));
            File.Delete(Path.Combine(directory, "qr-metrics.jsonl"));
            File.Delete(Path.Combine(directory, "settings.json"));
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
        var handshake = (await MockHandshakeAsync(stream, udp, identity, expectedMode, ct))!;
        using var codec = handshake.Codec;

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
            return new MockPhoneResult(handshake.ClientIdentity, handshake.ClientEphemeral,
                await stream.ReadAsync(new byte[1], ct) == 0);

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
            return new MockPhoneResult(handshake.ClientIdentity, handshake.ClientEphemeral,
                await stream.ReadAsync(new byte[1], ct) == 0);
        }
        finally
        {
            await keepalive.CancelAsync();
            try { await pong; }
            catch (OperationCanceledException) when (keepalive.IsCancellationRequested) { }
        }
    }

    private sealed record MockHandshake(FrameCodec Codec, byte[] ClientIdentity, byte[] ClientEphemeral);

    private static async Task CheckPhaseTwoLoopbackAsync(string directory, TcpListener listener, ECDsa phoneId,
        CancellationToken ct)
    {
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string identityPath = Path.Combine(directory, "qr-identity.json");
        string settingsPath = Path.Combine(directory, "settings.json");
        string pendingMutePath = Path.Combine(directory, "pending_pc_mute.json");
        var muteBackend = new FakeEndpointMuteBackend(pendingMutePath);
        string locator = $"lan:127.0.0.1:{port}";
        var store = new IdentityStore(identityPath);
        await using var session = new MimiWireClientSession(identityPath, Path.Combine(directory, "qr-metrics.jsonl"),
            silentSink: true, settingsPath, ephemeralIdentity: false, muteBackend, pendingMutePath);

        using var offer = JsonDocument.Parse(session.CreateLanQrOffer(["127.0.0.1"]));
        var json = offer.RootElement;
        Equal(2, Int(json, "v"), "QR offer version");
        Check(Guid.TryParse(Str(json, "id"), out _), "QR offer identity UUID");
        Equal("127.0.0.1", Items(json, "ips").Single().GetString(), "QR offer address");
        Equal(49160, Int(json, "port"), "QR offer default port");
        string fingerprint = Str(json, "pub_fp_sha256_b64");
        byte[] secret = Convert.FromBase64String(Str(json, "qr_secret_b64"));
        Equal(32, secret.Length, "QR offer secret");
        Equal(32, Convert.FromBase64String(fingerprint).Length, "QR offer fingerprint");

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udp.Client.ReceiveBufferSize = 1024 * 1024;
        byte[] wrong = (byte[])secret.Clone();
        wrong[0] ^= 1;
        Task rejected = session.ConnectLanQrAsync("127.0.0.1", port, ct);
        using (var wrongPeer = await listener.AcceptTcpClientAsync(ct))
            Check(await MockHandshakeAsync(wrongPeer.GetStream(), udp, phoneId, PairingMode.Qr, ct,
                wrong, fingerprint, expectWrongSecret: true) is null, "mock received QR rejection");
        await ExpectFailureAsync<PairingException>(rejected, "bad QR secret");
        Check(store.PinFor(locator) is null && session.GetSnapshot().PairingState != PairingState.Paired,
            "wrong QR secret cannot establish a pin");

        Task readyOnly = session.ConnectLanQrAsync("127.0.0.1", port, ct);
        using (var incompletePeer = await listener.AcceptTcpClientAsync(ct))
        {
            var incomplete = (await MockHandshakeAsync(incompletePeer.GetStream(), udp, phoneId,
                PairingMode.Qr, ct, secret, fingerprint))!;
            incomplete.Codec.Dispose();
        }
        await ExpectFailureAsync<IOException>(readyOnly, "READY without encrypted hello");
        Check(store.PinFor(locator) is null && session.GetSnapshot().PairingState != PairingState.Paired,
            "READY without authenticated phone hello cannot establish a pin");

        Task connecting = session.ConnectLanQrAsync("127.0.0.1", port, ct);
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        tcp.NoDelay = true;
        NetworkStream stream = tcp.GetStream();
        var handshake = (await MockHandshakeAsync(stream, udp, phoneId, PairingMode.Qr, ct, secret, fingerprint))!;
        using var codec = handshake.Codec;
        Check(!connecting.IsCompleted && store.PinFor(locator) is null, "pin is tentative before phone hello");
        Task Send<T>(T control) => HandshakeClient.WriteMessageAsync(stream,
            codec.Encode(FrameType.ControlJson, JsonSerializer.SerializeToUtf8Bytes(control), FrameLink.Stream), ct);
        await Send(new
        {
            v = 1, op = "hello", device_id = "406d42d7-53bb-4641-bfb5-25846e7ccc57",
            device_name = "Mock XT2125-4", platform = "android", app_ver = "2.0.0",
            capabilities = new[] { "opus", "pcm16", "red" }
        });
        var probe = await udp.ReceiveAsync(ct);
        Equal(FrameResult.Accept, codec.Open(probe.Buffer, FrameLink.Datagram, out var ping), "QR UDP bind");
        Equal(FrameType.Ping, ping!.Type, "QR UDP ping");
        IPEndPoint client = probe.RemoteEndPoint;
        await ReplyPongAsync(udp, codec, client, ping, ct);
        await connecting;
        Equal(PairingState.Paired, session.GetSnapshot().PairingState, "mutual QR pairing success");
        Equal(ProtocolCrypto.Fingerprint(ProtocolCrypto.ExportPoint(phoneId.ExportParameters(false))),
            store.PinFor(locator), "QR pin after authenticated hello");
        await ExpectFailureAsync<InvalidOperationException>(session.ConnectLanQrAsync("127.0.0.1", port, ct),
            "successful QR offer is retired");
        Console.WriteLine("PASS mutual-auth QR v2, wrong-secret rejection and durable pin only after READY plus encrypted hello");

        session.SetMutePcSpeakersWhenStreaming(true);
        await session.StartPcAudioAsync(syntheticTone: true, ct);
        await WaitSnapshotAsync(session, s => s.PcSpeakerMutedByMimiWire, ct);
        Check(muteBackend.IsMuted("speaker"), "Stream 2 alone mutes the default speakers");
        var pcStart = await ReadControlAsync(stream, codec, "stream_start", 2, ct);
        Equal("opus", Str(pcStart, "codec"), "Stream 2 starts with Opus");
        Equal(160, Int(pcStart, "bitrate_kbps"), "Stream 2 balanced bitrate");
        int pcEpoch = Int(pcStart, "cfg_epoch");
        var first = await ReadPcAudioAsync(udp, codec, client, _ => true, ct);
        Equal((byte)2, first.Header.Flags, "first audible Stream 2 packet signals epoch");
        Equal(0U, first.Header.Seq, "first Stream 2 session sequence");

        await session.StartPhoneMicAsync("raw", ct);
        var request = await ReadControlAsync(stream, codec, "stream_request", 3, ct);
        Check(request.GetProperty("enabled").GetBoolean(), "phone mic start request");
        Equal("raw", Str(request, "mic_processing"), "phone mic processing request");
        await Send(new { v = 1, op = "stream_state", stream_id = 3, state = "waiting_auth", detail = "mic_permission_denied" });
        var awaitingMic = await WaitSnapshotAsync(session, s => s.PhoneMic == StreamFlowState.WaitingAuth, ct);
        Equal(PeerCaptureAuthState.NotGranted, awaitingMic.PeerMicAuthState, "mic permission state");
        Equal(LinkState.Connected, awaitingMic.LinkState, "mic permission keeps link alive");
        var opus = new AudioStreamConfig("opus", 10, 160, 1, "audio", 1);
        await Send(opus.Control("stream_start", 1));
        await Send(opus.Control("stream_start", 3));
        await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == opus && s.PhoneMicConfig == opus &&
            s.PcSourceMuteConflictsWithStream1 && !s.PcSpeakerMutedByMimiWire, ct);
        Check(!muteBackend.IsMuted("speaker"), "starting Stream 1 restores the shared default speakers");
        session.SetLocalMuted(true);
        await WaitSnapshotAsync(session, s => !s.PcSourceMuteConflictsWithStream1 && s.PcSpeakerMutedByMimiWire, ct);
        Check(muteBackend.IsMuted("speaker"), "muting Stream 1 lets Stream 2 mute its source");
        session.SetLocalMuted(false);
        await WaitSnapshotAsync(session, s => s.PcSourceMuteConflictsWithStream1 && !s.PcSpeakerMutedByMimiWire, ct);
        Check(!muteBackend.IsMuted("speaker"), "unmuting Stream 1 restores the shared speakers again");
        await SendIncomingAudioAsync(udp, codec, client, opus, packets: 30, startSamples: 0, sendSync: true, ct);
        var live = await WaitSnapshotAsync(session, s => s is
        {
            PcSystem: StreamFlowState.ActiveAudible, PcPeakL: > .2f, PcPeakR: > .2f,
            PhoneMedia: StreamFlowState.ActiveAudible, PhoneMic: StreamFlowState.ActiveAudible,
            PeerMicAuthState: PeerCaptureAuthState.Granted,
            ReceiverStats.RxPackets: 30, MicReceiverStats.RxPackets: 30
        }, ct);
        Equal(0L, live.AuthFailures + live.ReplaysDropped, "all three streams authenticate");
        Console.WriteLine("PASS simultaneous phone media, PC 440 Hz stereo and phone mic, with independent mic authorization");

        var highRate = opus with { BitrateKbps = 320 };
        var beforeRateAck = await ReadPcAudioAsync(udp, codec, client, f => f.Header.Seq >= 4, ct);
        await Send(highRate.Control("config_propose", 2));
        var rateAck = await ReadControlAsync(stream, codec, "config_ack", 2, ct);
        Equal(320, Int(rateAck, "bitrate_kbps"), "Opus bitrate ACK");
        Equal(pcEpoch, Int(rateAck, "cfg_epoch"), "Opus bitrate retains epoch");
        var afterRateAck = await ReadPcAudioAsync(udp, codec, client, f => f.Header.Seq > beforeRateAck.Header.Seq, ct);
        Check((afterRateAck.Header.Flags & 2) == 0, "same codec sends no epoch sync");

        var pcm = new AudioStreamConfig("pcm16", 5, 1536, 0, "audio", 2);
        await Send((pcm with { FrameMs = 10 }).Control("config_propose", 2));
        var error = await ReadControlAsync(stream, codec, "error", 2, ct);
        Check(error.GetProperty("recoverable").GetBoolean(), "oversized UDP PCM yields recoverable error");
        Equal(320, session.GetSnapshot().PcAudioConfig?.BitrateKbps, "invalid proposal leaves Opus unchanged");

        await session.ApplyAudioSettingsAsync(session.GetAudioSettings() with { ActivePreset = "uncompressed_pcm" }, ct);
        var pcmAck = await ReadControlAsync(stream, codec, "config_ack", 2, ct);
        Equal("pcm16", Str(pcmAck, "codec"), "Stream 2 PCM ACK");
        Equal(5, Int(pcmAck, "frame_ms"), "Stream 2 PCM UDP frame duration");
        Equal((pcEpoch + 1) & 255, Int(pcmAck, "cfg_epoch"), "PCM codec increments Stream 2 epoch");
        foreach (int id in new[] { 1, 3 })
        {
            var proposal = await ReadControlAsync(stream, codec, "config_propose", id, ct);
            Equal("pcm16", Str(proposal, "codec"), $"Stream {id} PCM proposal");
            Equal(0, Int(proposal, "red_depth"), $"Stream {id} PCM proposal disables RED");
            await Send(pcm.Control("config_ack", id));
        }
        await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == pcm && s.PhoneMicConfig == pcm, ct);
        var pcPcm = await ReadPcAudioAsync(udp, codec, client, f => f.Type == FrameType.AudioPcm16, ct);
        Equal((byte)((pcEpoch + 1) & 255), pcPcm.Header.CfgEpoch, "PCM media matches ACK epoch");
        Check((pcPcm.Header.Flags & 2) != 0 && pcPcm.Header.Seq > afterRateAck.Header.Seq,
            "first PCM frame signals sync and keeps session sequence");
        CheckPcTonePcm(pcPcm);
        await SendIncomingAudioAsync(udp, codec, client, opus, packets: 1, startSamples: 14_400, sendSync: false, ct);
        Task pcmMedia = SendIncomingAudioAsync(udp, codec, client, pcm, packets: 60, startSamples: 14_880,
            sendSync: false, ct);
        await WaitSnapshotAsync(session, s => s is
        {
            ReceiverStats.RxPackets: >= 10, MicReceiverStats.RxPackets: >= 10,
            PeakL: > .05f, MicPeakL: > .05f
        }, ct);
        await pcmMedia;
        var switched = await WaitSnapshotAsync(session, s => s is
        {
            ReceiverStats.RxPackets: >= 60, MicReceiverStats.RxPackets: >= 60
        }, ct);
        Equal(60UL, switched.ReceiverStats.RxPackets, "Stream 1 discards stale epoch");
        Equal(60UL, switched.MicReceiverStats.RxPackets, "Stream 3 discards stale epoch");
        using (var saved = JsonDocument.Parse(File.ReadAllBytes(settingsPath)))
        {
            Equal(1, Int(saved.RootElement, "v"), "settings schema version");
            Equal("uncompressed_pcm", Str(saved.RootElement, "active_preset"), "active preset is persisted");
            Equal(5, saved.RootElement.GetProperty("presets").EnumerateObject().Count(), "five persisted presets");
            Check(saved.RootElement.TryGetProperty("custom", out _), "custom profile is persisted");
        }
        Equal("uncompressed_pcm", new SettingsStore(settingsPath, ephemeral: false).Load().ActivePreset,
            "settings reload through the production store");
        Console.WriteLine("PASS live config ACKs, same-epoch Opus bitrate, PCM epoch sync, stale rejection and preset persistence");

        await session.StopPhoneMicAsync();
        var stopRequest = await ReadControlAsync(stream, codec, "stream_request", 3, ct);
        Check(!stopRequest.GetProperty("enabled").GetBoolean(), "phone mic stop request");
        await session.StartPhoneMicAsync(ct: ct);
        await ReadControlAsync(stream, codec, "stream_request", 3, ct);
        await session.SetVirtualMicEndpointAsync(null);
        var endpointStop = await ReadControlAsync(stream, codec, "stream_stop", 3, ct);
        Equal("endpoint_lost", Str(endpointStop, "reason"), "mic endpoint loss reason");
        var missing = session.GetSnapshot();
        Equal(StreamFlowState.ErrorActionRequired, missing.PhoneMic, "missing mic endpoint requires user action");
        Equal(OutputEndpointState.EndpointMissing, missing.MicOutputEndpointState, "missing mic endpoint state");

        await session.SetVirtualMicEndpointAsync("test-cable");
        Equal(StreamFlowState.Off, session.GetSnapshot().PhoneMic, "restored mic endpoint clears the error");
        await Send(new
        {
            v = 1, op = "stream_start", stream_id = 3, cfg_epoch = 1, codec = "pcm16", sample_rate = 48000,
            channels = 2, frame_ms = 5, bitrate_kbps = 1536, red_depth = 0, mode = "audio"
        });
        await Send(new { v = 1, op = "error", message = "mic restoration check" });
        var restored = await WaitSnapshotAsync(session, s => s.StatusMessage == "mic restoration check", ct);
        Equal(StreamFlowState.Off, restored.PhoneMic, "unsolicited mic start after endpoint recovery is ignored");

        await Send(new { v = 1, op = "stream_stop", stream_id = 2, reason = "user_stop" });
        await WaitSnapshotAsync(session, s => s.PcSystem == StreamFlowState.Off, ct);
        await session.StartPcAudioAsync(syntheticTone: true, ct);
        await ReadControlAsync(stream, codec, "stream_start", 2, ct);
        await WaitSnapshotAsync(session, s => s.PcSourceMuteConflictsWithStream1 && !s.PcSpeakerMutedByMimiWire, ct);
        await session.StopPhoneMediaAsync();
        await ReadControlAsync(stream, codec, "stream_stop", 1, ct);
        await WaitSnapshotAsync(session, s => !s.PcSourceMuteConflictsWithStream1 && s.PcSpeakerMutedByMimiWire, ct);
        Check(muteBackend.IsMuted("speaker"), "stopping Stream 1 restores source mute while Stream 2 continues");
        long stopStart = Stopwatch.GetTimestamp();
        await session.StopPcAudioAsync();
        await session.StopPcAudioAsync();
        Check(Stopwatch.GetElapsedTime(stopStart) < TimeSpan.FromMilliseconds(200), "idempotent Stream 2 stop budget");
        Check(!session.GetSnapshot().PcSpeakerMutedByMimiWire && !muteBackend.IsMuted("speaker") && !File.Exists(pendingMutePath),
            "stopping Stream 2 restores the speakers and clears the pending record");
        Console.WriteLine("PASS Stream 1 and Stream 2 shared-endpoint conflict and mute lifecycle with fake speakers");
        var end = await ReadPcAudioAsync(udp, codec, client, f => (f.Header.Flags & 8) != 0, ct);
        Check((end.Header.Flags & 4) != 0 && end.Header.Seq > pcPcm.Header.Seq, "Stream 2 EOS is silent with fresh sequence");
        var stop = await ReadControlAsync(stream, codec, "stream_stop", 2, ct);
        Equal("user_stop", Str(stop, "reason"), "Stream 2 stop reason");
        await session.DisconnectAsync();

        using var receiver = new CoreReceiver(MwReceiverConfig.Balanced);
        EndpointStatus? status = null;
        using var renderer = new WasapiRenderer(new AudioOutputPump(receiver), result => Volatile.Write(ref status, result),
            allowDefault: false);
        foreach (string? endpoint in new string?[] { null, "{0.0.0.00000000}.{00000000-0000-0000-0000-000000000001}" })
        {
            await renderer.SelectAsync(endpoint).WaitAsync(ct);
            Check(Volatile.Read(ref status) is { State: OutputEndpointState.EndpointMissing, Endpoint: null },
                "strict WASAPI renderer refuses cleared or invalid endpoint without opening speakers");
        }
        Console.WriteLine("PASS remote and local stream stops, Stream 2 EOS and strict Virtual Mic endpoint selection");
    }

    private static async Task ExpectFailureAsync<T>(Task task, string detail) where T : Exception
    {
        try { await task; }
        catch (T) { return; }
        throw new InvalidDataException($"Expected {typeof(T).Name}: {detail}");
    }

    private static async Task<JsonElement> ReadControlAsync(Stream stream, FrameCodec codec, string op, int id,
        CancellationToken ct)
    {
        while (true)
        {
            byte[] wire = await HandshakeClient.ReadMessageAsync(stream, 4128, ct);
            Equal(FrameResult.Accept, codec.Open(wire, FrameLink.Stream, out var control), "mock authenticated PC control");
            Equal(FrameType.ControlJson, control!.Type, "mock PC TCP control type");
            using var doc = JsonDocument.Parse(control.Payload);
            if (Str(doc.RootElement, "op") == op && doc.RootElement.TryGetProperty("stream_id", out var streamId) &&
                streamId.GetInt32() == id)
                return doc.RootElement.Clone();
        }
    }

    private static async Task<DecodedFrame> ReadPcAudioAsync(UdpClient udp, FrameCodec codec, IPEndPoint client,
        Func<DecodedFrame, bool> condition, CancellationToken ct)
    {
        while (true)
        {
            var packet = await udp.ReceiveAsync(ct);
            Equal(client, packet.RemoteEndPoint, "Stream 2 uses the bound UDP socket");
            Equal(FrameResult.Accept, codec.Open(packet.Buffer, FrameLink.Datagram, out var frame),
                "mock authenticated PC datagram");
            if (frame!.Type == FrameType.Ping)
                await ReplyPongAsync(udp, codec, client, frame, ct);
            else if (frame.Header.StreamId == 2 && condition(frame))
                return frame;
        }
    }

    private static void CheckPcTonePcm(DecodedFrame frame)
    {
        Equal(960, frame.Payload.Length, "Stream 2 PCM fits UDP budget");
        int zeroCrossings = 0;
        int energy = 0;
        short last = 0;
        for (int i = 0; i < frame.Payload.Length; i += 4)
        {
            short left = BinaryPrimitives.ReadInt16LittleEndian(frame.Payload.AsSpan(i));
            Equal(left, BinaryPrimitives.ReadInt16LittleEndian(frame.Payload.AsSpan(i + 2)), "stereo tone channels");
            energy += Math.Abs((int)left);
            if (i > 0 && (last < 0) != (left < 0))
                zeroCrossings++;
            last = left;
        }
        Check(zeroCrossings is 4 or 5 && energy > 1_000_000, "440 Hz audible stereo at 48 kHz");
    }

    private static async Task SendIncomingAudioAsync(UdpClient udp, FrameCodec codec, IPEndPoint client,
        AudioStreamConfig config, int packets, ulong startSamples, bool sendSync, CancellationToken ct)
    {
        var encoderConfig = config.ToEncoder();
        using var media = new CoreEncoder(encoderConfig with { StreamId = 1 });
        using var mic = new CoreEncoder(encoderConfig with { StreamId = 3 });
        var samples = new float[config.FrameMs * 96];
        var payload = new byte[1200];
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < packets; i++)
        {
            TimeSpan delay = TimeSpan.FromMilliseconds(i * config.FrameMs) - Stopwatch.GetElapsedTime(started);
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct);
            ulong timestamp = startSamples + (ulong)(i * samples.Length / 2);
            for (int j = 0; j < samples.Length / 2; j++)
                samples[2 * j] = samples[2 * j + 1] = .35f * (float)Math.Sin((timestamp + (ulong)j) * 2 * Math.PI * 440 / 48000);
            await SendAudioAsync(media, 1, timestamp);
            await SendAudioAsync(mic, 3, timestamp);
        }

        async Task SendAudioAsync(CoreEncoder encoder, byte id, ulong timestamp)
        {
            long sequence = codec.Reserve(id);
            Equal(MwStatus.Ok, encoder.Encode(samples, timestamp, (uint)sequence, payload, out var header),
                $"mock encoded Stream {id}");
            if (!sendSync)
                header.Flags &= 0xfd;
            byte[] wire = codec.Seal(header, payload.AsSpan(0, header.PayloadLen), FrameLink.Datagram, sequence);
            await udp.SendAsync(wire, client, ct);
        }
    }

    private static async Task<MockHandshake?> MockHandshakeAsync(Stream stream, UdpClient udp, ECDsa identity,
        PairingMode mode, CancellationToken ct, byte[]? qr = null, string? fingerprint = null,
        bool expectWrongSecret = false)
    {
        byte[] commit = await HandshakeClient.ReadMessageAsync(stream, 36, ct);
        Equal(36, commit.Length, "mock HS_CLIENT_COMMIT length");
        Bytes([1, 2, (byte)mode, 1], commit.AsSpan(0, 4), "mock HS_CLIENT_COMMIT prefix");
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicEph = ProtocolCrypto.ExportPoint(eph.ExportParameters(false));
        byte[] publicId = ProtocolCrypto.ExportPoint(identity.ExportParameters(false));
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        ushort port = (ushort)((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var portBytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(portBytes, port);
        await HandshakeClient.WriteMessageAsync(stream, (byte[])[2, 0, ..nonce, ..publicEph, ..publicId, ..portBytes], ct);

        byte[] reveal = await HandshakeClient.ReadMessageAsync(stream, 163, ct);
        Equal(163, reveal.Length, "mock HS_CLIENT_REVEAL length");
        Equal((byte)3, reveal[0], "mock HS_CLIENT_REVEAL type");
        byte[] clientNonce = reveal[1..33], clientEph = reveal[33..98], clientId = reveal[98..163];
        Bytes(commit.AsSpan(4), ProtocolCrypto.ClientCommit(mode, TransportMode.LanSplitUdp,
            clientNonce, clientEph, clientId), "mock verified commitment");
        if (mode == PairingMode.Qr)
            Equal(fingerprint, ProtocolCrypto.Fingerprint(clientId), "mock verified QR fingerprint");

        byte[] transcript = ProtocolCrypto.Transcript(mode, TransportMode.LanSplitUdp, port,
            clientNonce, clientEph, clientId, nonce, publicEph, publicId, qr ?? []);
        byte[] hash = SHA256.HashData(transcript);
        byte[] signature = ProtocolCrypto.Sign(identity, client: false, hash);
        await HandshakeClient.WriteMessageAsync(stream, (byte[])[4, 0, ..signature], ct);
        byte[] finish = await HandshakeClient.ReadMessageAsync(stream, 66, ct);
        if (expectWrongSecret)
        {
            Bytes([5, 2], finish, "wrong QR secret rejects the server signature");
            return null;
        }
        Equal(66, finish.Length, "mock HS_CLIENT_FINISH length");
        Bytes([5, 0], finish.AsSpan(0, 2), "mock HS_CLIENT_FINISH prefix");
        Check(ProtocolCrypto.Verify(clientId, client: true, hash, finish.AsSpan(2)), "mock verified signed client finish");
        await HandshakeClient.WriteMessageAsync(stream, new byte[] { 6, 0 }, ct);

        byte[] keys = ProtocolCrypto.KeySchedule(ProtocolCrypto.DeriveSharedSecret(eph, clientEph), hash);
        var codec = new FrameCodec(keys, WireDirection.PhoneToPc);
        try
        {
            byte[] encryptedHello = await HandshakeClient.ReadMessageAsync(stream, 4128, ct);
            Equal(FrameResult.Accept, codec.Open(encryptedHello, FrameLink.Stream, out var pc), "mock authenticated PC hello");
            Equal(0U, pc!.Header.Seq, "PC encrypted hello sequence");
            using var json = JsonDocument.Parse(pc.Payload);
            Equal("hello", Str(json.RootElement, "op"), "PC hello operation");
            Equal("win11", Str(json.RootElement, "platform"), "PC hello platform");
            return new MockHandshake(codec, clientId, clientEph);
        }
        catch
        {
            codec.Dispose();
            throw;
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
            try { await Task.Delay(10, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Loopback snapshot did not advance: {snapshot}");
            }
            snapshot = session.GetSnapshot();
        }
        return snapshot;
    }
}
