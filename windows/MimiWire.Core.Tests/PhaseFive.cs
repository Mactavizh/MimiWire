using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Protocol;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private static async Task CheckPcMicAndTransportSwitchAsync()
    {
        CheckSyntheticPcMicPacing();
        string telemetryPath = Path.GetTempFileName();
        RndisDetector.AllowLoopbackForTesting = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            CancellationToken ct = timeout.Token;
            using var phoneId = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            const string host = "127.0.0.1";
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var opus = new AudioStreamConfig("opus", 10, 160, 1, "audio");
            await using var session = new MimiWireClientSession(null, telemetryPath, silentSink: true,
                settingsPath: null, ephemeralIdentity: true);
            session.SetPcMicEndpoint("test-endpoint-id");
            Equal("test-endpoint-id", session.GetSnapshot().SelectedPcMicEndpointId, "selected PC microphone endpoint");
            session.SetPcMicEndpoint(null);
            Check(session.GetSnapshot().SelectedPcMicEndpointId is null, "default PC microphone endpoint");

            Task connecting = session.ConnectLanAsync(host, port, autoAcceptSas: true, ct);
            using var firstPeer = await listener.AcceptTcpClientAsync(ct);
            using var firstUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Stream firstStream = firstPeer.GetStream();
            var (firstHandshake, firstClient) = await BindPhaseFivePeerAsync(firstStream, firstUdp, phoneId, ct);
            using var firstCodec = firstHandshake.Codec;
            await connecting;
            string? firstSessionId = session.GetSnapshot().SessionId;

            await session.StartPcMicAsync(syntheticTone: true, ct);
            var micStart = await ReadControlAsync(firstStream, firstCodec, "stream_start", 4, ct);
            Equal("opus", Str(micStart, "codec"), "Stream 4 start codec");
            Equal(0, Int(micStart, "cfg_epoch"), "Stream 4 start epoch");
            var starting = await ReadControlAsync(firstStream, firstCodec, "stream_state", 4, ct);
            Equal("capturing_silent", Str(starting, "state"), "Stream 4 initial state");
            var (firstMic, _) = await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient,
                frame => frame.Header.StreamId == 4, ct);
            Equal(FrameType.AudioOpus, firstMic.Type, "first authenticated Stream 4 media codec");
            Equal(0U, firstMic.Header.Seq, "first Stream 4 sequence");
            Equal((byte)0, firstMic.Header.CfgEpoch, "first Stream 4 media epoch");
            Equal(0x02, firstMic.Header.Flags & 0x06, "first Stream 4 frame is audible with epoch sync");

            await session.StartPcAudioAsync(syntheticTone: true, ct);
            await ReadControlAsync(firstStream, firstCodec, "stream_start", 2, ct);
            var (firstSystem, _) = await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient,
                frame => frame.Header.StreamId == 2, ct);
            Equal(0U, firstSystem.Header.Seq, "Stream 2 sequence is independent of Stream 4");
            await WaitSnapshotAsync(session, s => s is
            {
                PcSystem: StreamFlowState.ActiveAudible, PcMic: StreamFlowState.ActiveAudible,
                PcMicPeakL: > .3f, PcMicPeakR: > .3f
            }, ct);

            var pcm = new AudioStreamConfig("pcm16", 5, 1536, 0, "audio");
            await SendPhaseFiveControlAsync(firstStream, firstCodec, pcm.Control("config_propose", 4), ct);
            var ack = await ReadControlAsync(firstStream, firstCodec, "config_ack", 4, ct);
            Equal("pcm16", Str(ack, "codec"), "Stream 4 live codec acknowledgement");
            Equal(1, Int(ack, "cfg_epoch"), "Stream 4 codec change advances epoch");
            var (micPcm, _) = await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient,
                frame => frame.Header.StreamId == 4 && frame.Type == FrameType.AudioPcm16, ct);
            Equal((byte)1, micPcm.Header.CfgEpoch, "Stream 4 PCM media epoch");
            Equal(0x02, micPcm.Header.Flags & 0x02, "Stream 4 PCM epoch sync");
            Check(micPcm.Header.Seq > firstMic.Header.Seq, "Stream 4 sequence advances across encoder recreation");
            CheckPcTonePcm(micPcm);
            Equal(opus, session.GetSnapshot().PcAudioConfig, "Stream 4 proposal preserves Stream 2 configuration");

            await session.ApplyAudioSettingsAsync(session.GetAudioSettings() with { ActivePreset = "balanced" }, ct);
            await ReadControlAsync(firstStream, firstCodec, "config_ack", 2, ct);
            ack = await ReadControlAsync(firstStream, firstCodec, "config_ack", 4, ct);
            Equal("opus", Str(ack, "codec"), "local audio settings reconfigure Stream 4");
            Equal(2, Int(ack, "cfg_epoch"), "local Stream 4 codec change advances epoch");

            while (!ReadPhaseFiveMetrics(telemetryPath).Any(row => row is (4, 2)))
                await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient, _ => true, ct);
            await session.StopPcMicAsync();
            var (eos, _) = await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient,
                frame => frame.Header.StreamId == 4 && (frame.Header.Flags & 8) != 0, ct);
            Equal(0x0c, eos.Header.Flags & 0x0c, "Stream 4 EOS is marked silent");
            Equal((byte)2, eos.Header.CfgEpoch, "Stream 4 EOS uses the current epoch");
            var stop = await ReadControlAsync(firstStream, firstCodec, "stream_stop", 4, ct);
            Equal("user_stop", Str(stop, "reason"), "Stream 4 local stop reason");
            Check(session.GetSnapshot() is { PcMic: StreamFlowState.Off, PcMicConfig: null, PcMicPeakL: 0, PcMicPeakR: 0 },
                "Stream 4 stop clears state, config and levels");
            var stoppedMetrics = ReadPhaseFiveMetrics(telemetryPath);
            int systemMetrics = stoppedMetrics.Count(row => row.StreamId == 2);
            (int StreamId, int Epoch)[] currentMetrics;
            do
            {
                await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient, frame => frame.Header.StreamId == 2, ct);
                currentMetrics = ReadPhaseFiveMetrics(telemetryPath);
            } while (currentMetrics.Count(row => row.StreamId == 2) <= systemMetrics);
            Equal(stoppedMetrics.Count(row => row.StreamId == 4), currentMetrics.Count(row => row.StreamId == 4),
                "metrics tick emits Stream 2 and omits stopped Stream 4");

            await session.StartPcMicAsync(syntheticTone: true, ct);
            var restarted = await ReadControlAsync(firstStream, firstCodec, "stream_start", 4, ct);
            Equal(2, Int(restarted, "cfg_epoch"), "Stream 4 restart on the same link retains epoch");
            var (beforeFailure, _) = await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient,
                frame => frame.Header.StreamId == 4, ct);
            Check(beforeFailure.Header.Seq > eos.Header.Seq, "Stream 4 restart retains sequence space");
            await ExpectFailureAsync<IOException>(session.SwitchTransportAsync(TransportKind.BtRfcomm,
                "invalid-mac", autoAcceptSas: true, ct: ct), "invalid Bluetooth switch pre-flight");
            var (afterFailure, _) = await ReadPhaseFiveMediaAsync(firstUdp, firstCodec, firstClient,
                frame => frame.Header.StreamId == 4, ct);
            Equal(beforeFailure.Header.Seq + 1, afterFailure.Header.Seq, "pre-flight failure preserves Stream 4 pacing");
            var intact = session.GetSnapshot();
            var oldSessionStop = TrayStreamCommand.From(intact, 3);
            Equal(firstSessionId, intact.SessionId, "pre-flight failure preserves session");
            Check(intact is { LinkState: LinkState.Connected, TransportKind: TransportKind.LanUdp,
                PcSystem: StreamFlowState.ActiveAudible, PcMic: StreamFlowState.ActiveAudible },
                "pre-flight failure preserves transport and both senders");
            await session.SetVirtualMicEndpointAsync("test-cable");
            await session.StartPhoneMicAsync(ct: ct);
            await ReadControlAsync(firstStream, firstCodec, "stream_request", 3, ct);
            await SendPhaseFiveControlAsync(firstStream, firstCodec, opus.Control("stream_start", 3), ct);
            await WaitSnapshotAsync(session, s => s.PhoneMic == StreamFlowState.Starting, ct);

            Task switching = session.SwitchTransportAsync(TransportKind.UsbRndis, host, port, autoAcceptSas: true, ct);
            using var secondPeer = await listener.AcceptTcpClientAsync(ct);
            using var secondUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Stream secondStream = secondPeer.GetStream();
            var (secondHandshake, secondClient) = await BindPhaseFivePeerAsync(secondStream, secondUdp, phoneId, ct);
            using var secondCodec = secondHandshake.Codec;
            await switching;
            var closeBuffer = new byte[4096];
            while (await firstStream.ReadAsync(closeBuffer, ct) > 0) { }
            Bytes(firstHandshake.ClientIdentity, secondHandshake.ClientIdentity, "switch retains PC identity");
            Check(!firstHandshake.ClientEphemeral.AsSpan().SequenceEqual(secondHandshake.ClientEphemeral),
                "switch negotiates fresh PC ECDH");
            await CheckRestoredControlsAsync(secondStream, secondCodec, ct);
            var restored = new HashSet<byte>();
            while (restored.Count < 2)
            {
                var (frame, wire) = await ReadPhaseFiveMediaAsync(secondUdp, secondCodec, secondClient, _ => true, ct);
                if (!restored.Add(frame.Header.StreamId))
                    continue;
                Check(frame.Header.StreamId is 2 or 4, "only PC-initiated streams are restored");
                Equal(0U, frame.Header.Seq, "fresh link starts each media sequence at zero");
                Equal((byte)0, frame.Header.CfgEpoch, "fresh link starts each media epoch at zero");
                Equal(FrameType.AudioOpus, frame.Type, "fresh link authenticated restored media");
                firstCodec.SeedReplay(frame.Header.StreamId, -1, 0);
                Equal(FrameResult.BadTag, firstCodec.Open(wire, FrameLink.Datagram, out _), "old keys reject new link media");
            }
            var switched = await WaitSnapshotAsync(session, s =>
                s.PcSystem == StreamFlowState.ActiveAudible && s.PcMic == StreamFlowState.ActiveAudible, ct);
            Check(switched.SessionId != firstSessionId, "transport switch establishes a new session");
            Equal<TransportKind?>(TransportKind.UsbRndis, switched.TransportKind, "session switched to RNDIS");
            Equal(StreamFlowState.Off, switched.PhoneMic, "Stream 3 remains off on new transport");

            await session.ExecuteTrayStreamCommandAsync(oldSessionStop);
            Equal(StreamFlowState.ActiveAudible, session.GetSnapshot().PcMic, "old tray command cannot stop the new session's mic");
            var menuStop = TrayStreamCommand.From(switched, 3);
            Equal(TrayStreamAction.Stop, menuStop.Action, "active PC mic menu opens with Stop");

            await SendPhaseFiveControlAsync(secondStream, secondCodec,
                new { v = 1, op = "stream_stop", stream_id = 4, reason = "user_stop" }, ct);
            var remoteStop = await WaitSnapshotAsync(session, s => s.PcMic == StreamFlowState.Off, ct);
            Equal(StreamFlowState.ActiveAudible, remoteStop.PcSystem, "remote Stream 4 stop leaves Stream 2 active");
            await session.ExecuteTrayStreamCommandAsync(menuStop);
            Check(session.GetSnapshot() is { PcMic: StreamFlowState.Off, PcMicConfig: null },
                "clicking the original tray Stop after the peer stopped the PC mic leaves it off");

            // Regression: queued tray Start cancelled by StopAllStreamsAsync while prior stop finishes.
            await session.StartPcMicAsync(syntheticTone: true, ct);
            await WaitSnapshotAsync(session, s => s.PcMic == StreamFlowState.ActiveAudible, ct);
            var stopInFlight = session.StopPcMicAsync();
            var trayStartWhileStopping = session.ExecuteTrayStreamCommandAsync(
                new TrayStreamCommand(switched.SessionId, 3, TrayStreamAction.Start));
            var stopAll = session.StopAllStreamsAsync();
            await Task.WhenAll(stopInFlight, trayStartWhileStopping, stopAll);
            Check(session.GetSnapshot() is { PcMic: StreamFlowState.Off, PcMicConfig: null },
                "StopAllStreamsAsync cancels a queued tray PC mic Start");
            Console.WriteLine("PASS tray PC mic Stop stays idempotent, StopAll cancels queued Start, and stale session commands drop");
            await session.DisconnectAsync();
        }
        finally
        {
            RndisDetector.AllowLoopbackForTesting = false;
            File.Delete(telemetryPath);
        }
        Console.WriteLine("PASS Stream 4 encrypted media, reconfiguration, EOS and metrics, and fresh-key LAN to RNDIS switch");
    }

    private static void CheckSyntheticPcMicPacing()
    {
        foreach (int frameMs in new[] { 5, 10, 20 })
        {
            const ulong start = 1_000_000;
            const ulong mediaDeadline = 60_000;
            ulong period = (ulong)frameMs * 1000;
            var stereo = new float[frameMs * 96];
            using var capture = new WasapiMicCapture(null, syntheticTone: true, mediaDeadline);
            Check(capture.Started.IsCompletedSuccessfully, "synthetic microphone starts without a device");
            Check(!capture.TryReadFrame(stereo, frameMs, start, out _, out _, out _), "capture starts on its first tick");
            Check(!capture.TryReadFrame(stereo, frameMs, start + period - 1, out _, out _, out _), "capture waits for frame due time");
            Check(capture.TryReadFrame(stereo, frameMs, start + period, out ulong ts, out ulong deadline, out bool silent),
                "synthetic frame is due");
            Equal((ulong)frameMs * 48, ts, "capture timestamp uses the 48 kHz clock");
            Equal(start + period + mediaDeadline, deadline, "capture uses the transport deadline");
            Check(!silent && capture.PeakL == capture.PeakR && capture.RmsL == capture.RmsR && capture.RmsL > .2f,
                "synthetic microphone produces an audible stereo signal");
            long before = GC.GetAllocatedBytesForCurrentThread();
            bool paced = true;
            for (ulong tick = 2; tick < 100; tick++)
                paced &= capture.TryReadFrame(stereo, frameMs, start + tick * period, out _, out _, out _);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(paced, "every synthetic microphone frame is delivered on its tick");
            Equal(0L, allocated, "microphone capture frame reads are allocation-free");
        }
    }

    private static async Task<(MockHandshake Handshake, IPEndPoint Client)> BindPhaseFivePeerAsync(
        Stream stream, UdpClient udp, ECDsa phoneId, CancellationToken ct, PairingMode mode = PairingMode.Sas)
    {
        var handshake = (await MockHandshakeAsync(stream, udp, phoneId, mode, ct))!;
        try
        {
            await SendPhaseFiveControlAsync(stream, handshake.Codec, new
            {
                v = 1, op = "hello", device_id = "phase-five-phone", device_name = "Phase Five mock",
                platform = "android", app_ver = "1.0.0", capabilities = new[] { "opus", "pcm16", "red" }
            }, ct);
            var packet = await udp.ReceiveAsync(ct);
            Equal(FrameResult.Accept, handshake.Codec.Open(packet.Buffer, FrameLink.Datagram, out var ping),
                "authenticated switch UDP binding probe");
            Equal(FrameType.Ping, ping!.Type, "switch UDP binding probe type");
            await ReplyPongAsync(udp, handshake.Codec, packet.RemoteEndPoint, ping, ct);
            return (handshake, packet.RemoteEndPoint);
        }
        catch
        {
            handshake.Codec.Dispose();
            throw;
        }
    }

    private static Task SendPhaseFiveControlAsync(Stream stream, FrameCodec codec, object value, CancellationToken ct) =>
        HandshakeClient.WriteMessageAsync(stream,
            codec.Encode(FrameType.ControlJson, JsonSerializer.SerializeToUtf8Bytes(value), FrameLink.Stream), ct);

    private static async Task<(DecodedFrame Frame, byte[] Wire)> ReadPhaseFiveMediaAsync(UdpClient udp, FrameCodec codec,
        IPEndPoint client, Func<DecodedFrame, bool> match, CancellationToken ct)
    {
        while (true)
        {
            var packet = await udp.ReceiveAsync(ct);
            Equal(client, packet.RemoteEndPoint, "phase five uses the bound media socket");
            Equal(FrameResult.Accept, codec.Open(packet.Buffer, FrameLink.Datagram, out var frame),
                "phase five authenticates UDP media");
            if (frame!.Type == FrameType.Ping)
                await ReplyPongAsync(udp, codec, client, frame, ct);
            else if (match(frame))
                return (frame, packet.Buffer);
        }
    }

    private static async Task CheckRestoredControlsAsync(Stream stream, FrameCodec codec, CancellationToken ct)
    {
        var active = new HashSet<int>();
        var started = new HashSet<int>();
        while (active.Count < 2)
        {
            byte[] wire = await HandshakeClient.ReadMessageAsync(stream, 4128, ct);
            Equal(FrameResult.Accept, codec.Open(wire, FrameLink.Stream, out var frame), "authenticated switch control");
            using var doc = JsonDocument.Parse(frame!.Payload);
            var control = doc.RootElement;
            int id = Int(control, "stream_id");
            Check(id is 2 or 4, "switch does not request Stream 3");
            if (Str(control, "op") == "stream_start")
                Check(started.Add(id), "switch starts each PC sender once");
            if (Str(control, "op") == "stream_state" && Str(control, "state") == "active")
            {
                Check(started.Contains(id), "restored sender starts before active state");
                active.Add(id);
            }
        }
    }

    private static (int StreamId, int Epoch)[] ReadPhaseFiveMetrics(string path)
    {
        var rows = new List<(int, int)>();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        // A telemetry write may append concurrently. Parse only complete lines.
        string contents = reader.ReadToEnd();
        int end = contents.LastIndexOf('\n');
        foreach (string line in contents[..Math.Max(0, end)].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (Str(row, "event") == "metrics")
                rows.Add((Int(row, "stream_id"), Int(row, "cfg_epoch")));
        }
        return rows.ToArray();
    }
}
