using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Config;
using MimiWire.Core.Protocol;
using MimiWire.Core.Session;
using MimiWire.Core.Telemetry;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private static void CheckBluetoothAddresses()
    {
        const ulong expected = 0x0200000000B4;
        const string canonical = "02:00:00:00:00:B4";
        foreach (string text in new[] { canonical, "02-00-00-00-00-b4", "0200000000B4" })
        {
            Check(BluetoothRfcommTransport.TryParseAddress(text, out ulong address), $"parse {text}");
            Equal(expected, address, "Bluetooth address numeric byte order");
            Equal(canonical, BluetoothRfcommTransport.FormatAddress(address), "Bluetooth MAC round trip");
        }
        foreach (string text in new[] { "", "0200000000B", "000200000000B4", "0G00000000B4", "0200000000B\0",
            "02:00:00:00:00:B", "02-00:00-00-00-b4", "02:00:00:00:00:X4", "02 00 00 00 00 B4" })
            Check(!BluetoothRfcommTransport.TryParseAddress(text, out _), $"reject '{text}'");
        Equal("00:01:02:03:04:05", BluetoothRfcommTransport.FormatAddress(0x000102030405), "zero-padded MAC octets");
        Console.WriteLine("PASS Bluetooth MAC parsing, byte order and canonical formatting");
    }

    private static void CheckBluetoothPresets()
    {
        const TransportKind bluetooth = TransportKind.BtRfcomm;
        var stable = new AudioSettings { ActivePreset = "bt_stable" };
        var config = AudioPresets.Resolve(stable, bluetooth);
        Check(config is { Codec: "opus", FrameMs: 20, BitrateKbps: 112, RedDepth: 0 }, "bt_stable wire configuration");
        var receiver = AudioPresets.Receiver(stable, bluetooth);
        Check(receiver is { TargetBufMs: 140, MinBufMs: 120, MaxBufMs: 240, Adaptive: 1 }, "bt_stable jitter buffer");
        foreach (var pcm in new[]
        {
            new AudioSettings { ActivePreset = "uncompressed_pcm" },
            new AudioSettings { ActivePreset = "custom", Custom = new CustomAudioProfile(Codec: "pcm16") }
        })
        {
            bool rejected = false;
            try { AudioPresets.Resolve(pcm, bluetooth); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "explicit Bluetooth PCM16 is rejected");
            Equal(config, AudioPresets.ResolveForTransport(pcm, bluetooth), "saved PCM16 falls back to bt_stable");
            Equal(receiver, AudioPresets.Receiver(pcm, bluetooth), "Bluetooth PCM16 receiver fallback");
            Equal("pcm16", AudioPresets.ResolveForTransport(pcm, TransportKind.UsbAdb).Codec, "ADB retains PCM16");
        }
        var balanced = new AudioSettings();
        Equal(AudioPresets.Resolve(balanced, bluetooth), AudioPresets.ResolveForTransport(balanced, bluetooth),
            "Bluetooth compatible preset remains selected");
        Equal(receiver, AudioPresets.Receiver(balanced, bluetooth), "balanced uses a deeper jitter buffer on Bluetooth");
        Check(AudioPresets.Receiver(balanced, TransportKind.LanUdp) is { TargetBufMs: 40, MaxBufMs: 120 },
            "LAN retains its jitter buffer");

        var custom = new AudioSettings
        {
            ActivePreset = "custom",
            Custom = new CustomAudioProfile(BufferMode: "fixed", TargetBufMs: 180, MaxBufMs: 300,
                GainDb: -3, LimiterEnabled: false)
        };
        Check(AudioPresets.Receiver(custom, bluetooth) is
            { TargetBufMs: 180, MinBufMs: 180, MaxBufMs: 300, Adaptive: 0, GainDb: -3, LimiterEnabled: 0 },
            "valid custom Bluetooth buffer and output parameters are retained");
        Check(AudioPresets.Receiver(custom with { Custom = custom.Custom with { TargetBufMs = 110, MaxBufMs = 200 } },
            bluetooth) is { TargetBufMs: 120, MaxBufMs: 240 }, "Bluetooth buffer floors apply to short custom targets");
        Console.WriteLine("PASS Bluetooth Opus, strict PCM16 rejection, automatic fallback and jitter buffer floors");
    }

    private static async Task CheckBluetoothPairingAndTelemetryAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mimiwire-bt-" + Guid.NewGuid().ToString("N"));
        string identityPath = Path.Combine(directory, "identity.json");
        string telemetryPath = Path.Combine(directory, "metrics.jsonl");
        const string locator = "bt:02:00:00:00:00:b4";
        const TransportKind bluetooth = TransportKind.BtRfcomm;
        try
        {
            var store = new IdentityStore(identityPath);
            store.Pin(locator, "bt-fingerprint");
            store.Pin("bt:02:00:00:00:00:b5", "other-bt-fingerprint");
            await using (var session = new MimiWireClientSession(identityPath, telemetryPath, silentSink: true))
            {
                Check(session.HasSavedPairing(bluetooth, " 02-00-00-00-00-B4 ", port: 0), "normalized Bluetooth locator");
                Check(!session.HasSavedPairing(bluetooth, "invalid"), "invalid MAC does not match a pairing");
                await session.RevokePairingAsync(bluetooth, "0200000000B4");
                Check(!session.HasSavedPairing(bluetooth, "02:00:00:00:00:b4") && store.PinFor(locator) is null,
                    "Bluetooth pairing was revoked from the store");
                Check(session.HasSavedPairing(bluetooth, "02:00:00:00:00:b5"), "other Bluetooth pairing is retained");
            }

            using (var writer = new JsonlTelemetryWriter(telemetryPath))
                writer.Metrics(new SessionSnapshot { TransportKind = bluetooth, PhoneMedia = StreamFlowState.ActiveAudible });
            var metrics = File.ReadLines(telemetryPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .Single(record => Str(record, "event") == "metrics");
            Equal("bt_rfcomm", Str(metrics, "transport"), "Bluetooth JSONL transport");
        }
        finally
        {
            File.Delete(identityPath);
            File.Delete(telemetryPath);
            if (Directory.Exists(directory))
                Directory.Delete(directory);
        }
        Console.WriteLine("PASS Bluetooth pairing locator, lookup, revocation and JSONL transport");
    }

    private static async Task CheckBluetoothStreamAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        CancellationToken ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 4096;
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        client.Client.Blocking = false;
        client.Client.SendBufferSize = 4096;
        peer.Client.ReceiveBufferSize = 4096;
        var stream = new BluetoothRfcommStream(new SafeSocketHandle(client.Client.Handle, ownsHandle: false));
        await using var transport = new BluetoothRfcommTransport(stream);
        Check(ReferenceEquals(stream, transport.Stream) && transport.KeepaliveLink == FrameLink.Stream,
            "Bluetooth media transport carries only a duplex stream");
        Equal(60_000UL, transport.MediaDeadlineUs, "Bluetooth 60 ms media deadline");

        // Exercise the Winsock stream and its poll paths without a Bluetooth radio.
        var buffer = new byte[3];
        var pendingRead = stream.ReadAsync(buffer.AsMemory(0, 1), ct).AsTask();
        Check(!pendingRead.IsCompleted, "empty read is pending");
        var peerStream = peer.GetStream();
        await peerStream.WriteAsync(new byte[] { 0x42 }, ct);
        Equal(1, await pendingRead.WaitAsync(ct), "Bluetooth stream partial read");
        Equal((byte)0x42, buffer[0], "Bluetooth stream read payload");
        await peerStream.WriteAsync(new byte[] { 0x43 }, ct);
        Equal(0x43, stream.ReadByte(), "Bluetooth synchronous read");

        stream.Write(new byte[] { 1, 2 });
        await stream.WriteAsync(new byte[] { 3 }, ct);
        await peerStream.ReadExactlyAsync(buffer, ct);
        Bytes([1, 2, 3], buffer, "Bluetooth synchronous and asynchronous writes");

        using var cancelRead = new CancellationTokenSource();
        pendingRead = stream.ReadAsync(buffer, cancelRead.Token).AsTask();
        cancelRead.Cancel();
        await ExpectFailureAsync<OperationCanceledException>(pendingRead.WaitAsync(TimeSpan.FromSeconds(2)),
            "cancel pending stream read");
        await ExpectFailureAsync<OperationCanceledException>(stream.WriteAsync(buffer, cancelRead.Token).AsTask(),
            "canceled write");

        using var cancelWrite = new CancellationTokenSource();
        var burst = new byte[1024 * 1024];
        Task pendingWrite = Task.CompletedTask;
        for (int i = 0; i < 64 && pendingWrite.IsCompletedSuccessfully; i++)
            pendingWrite = stream.WriteAsync(burst, cancelWrite.Token).AsTask();
        if (pendingWrite.IsFaulted)
            await pendingWrite;
        Check(!pendingWrite.IsCompleted, "write to a saturated socket is pending");
        cancelWrite.Cancel();
        await ExpectFailureAsync<OperationCanceledException>(pendingWrite.WaitAsync(TimeSpan.FromSeconds(2)),
            "cancel pending stream write");

        pendingRead = stream.ReadAsync(buffer, ct).AsTask();
        await transport.DisposeAsync();
        Check(!stream.CanRead && !stream.CanWrite, "transport disposed its stream owner");
        await ExpectFailureAsync<ObjectDisposedException>(pendingRead.WaitAsync(ct), "dispose with pending stream read");
        Console.WriteLine("PASS RFCOMM stream I/O, cancellation, disposal and 60 ms deadline");
    }

    private static async Task CheckRootCaptureStateAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken ct = timeout.Token;
        string telemetry = Path.GetTempFileName();
        try
        {
            using var identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await using var session = new MimiWireClientSession(null, telemetry, silentSink: true,
                settingsPath: null, ephemeralIdentity: true);
            Task connecting = session.ConnectLanAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
                autoAcceptSas: true, ct);
            using var peer = await listener.AcceptTcpClientAsync(ct);
            var stream = peer.GetStream();
            using var codec = (await MockHandshakeAsync(stream, udp, identity, PairingMode.Sas, ct))!.Codec;

            Task SendAsync<T>(T control) => HandshakeClient.WriteMessageAsync(stream,
                codec.Encode(FrameType.ControlJson, JsonSerializer.SerializeToUtf8Bytes(control), FrameLink.Stream), ct);
            Task StateAsync(string state, string detail) =>
                SendAsync(new { v = 1, op = "stream_state", stream_id = 1, state, detail });

            await SendAsync(new { v = 1, op = "hello", device_id = "root-test", device_name = "Mock phone",
                platform = "android", app_ver = "1.0.0", capabilities = new[] { "root_capture" } });
            var probe = await udp.ReceiveAsync(ct);
            Equal(FrameResult.Accept, codec.Open(probe.Buffer, FrameLink.Datagram, out var ping), "root test UDP probe");
            await ReplyPongAsync(udp, codec, probe.RemoteEndPoint, ping!, ct);
            await connecting;

            await StateAsync("capturing_silent", "root_submix");
            await WaitSnapshotAsync(session, s => s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent, ct);
            await SendAsync(new AudioStreamConfig("opus", 10, 160, 1, "audio").Control("stream_start", 1));
            var started = await WaitSnapshotAsync(session, s => s.PhoneMediaConfig is not null, ct);
            Equal(PeerCaptureAuthState.AuthorizedPersistent, started.PeerCaptureState, "stream start preserves root authorization");
            await StateAsync("active", "media_projection");
            await WaitSnapshotAsync(session, s => s.PeerCaptureState == PeerCaptureAuthState.Authorized, ct);
            await StateAsync("active", "root_submix");
            await WaitSnapshotAsync(session, s => s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent, ct);
        }
        finally { File.Delete(telemetry); }
        Console.WriteLine("PASS persistent root capture authorization for silent and active phone audio");
    }
}
