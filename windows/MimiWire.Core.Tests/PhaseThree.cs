using System.Net;
using System.Net.NetworkInformation;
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
    private static void CheckRndisDetection()
    {
        var gateway = IPAddress.Parse("192.0.2.1");
        var localIp = IPAddress.Parse("192.0.2.20");
        var phone = new AdapterSnapshot("Ethernet 5", "Android Remote NDIS", OperationalStatus.Up,
            NetworkInterfaceType.Ethernet, [IPAddress.IPv6Loopback, IPAddress.Loopback, IPAddress.Parse("169.254.1.2"), localIp],
            [IPAddress.Parse("fe80::1"), gateway, IPAddress.Parse("192.0.2.254")], 20, IsBestRoute: true);
        var wifi = new AdapterSnapshot("Wi-Fi", "Wireless Adapter", OperationalStatus.Up, NetworkInterfaceType.Wireless80211,
            [IPAddress.Parse("198.51.100.9")], [IPAddress.Parse("198.51.100.1")], 10, IsBestRoute: false);

        var winner = RndisDetector.Analyze([phone, wifi]).Single();
        Equal("Ethernet 5", winner.AdapterName, "RNDIS adapter name");
        Equal("Android Remote NDIS", winner.Description, "RNDIS description");
        Equal(localIp.ToString(), winner.LocalIp, "first usable IPv4 unicast");
        Equal(gateway.ToString(), winner.PhoneGatewayIp, "first IPv4 gateway");
        Check(winner.HasDefaultGateway && winner.MayHijackDefaultRoute && winner.RouteWarning?.Contains("USB ADB") == true,
            "Windows best route triggers a warning even with a lower-metric default on Wi-Fi");

        var withoutBestRoute = phone with { IsBestRoute = false };
        var preferredWifi = RndisDetector.Analyze([withoutBestRoute, wifi]).Single();
        Check(preferredWifi.HasDefaultGateway && !preferredWifi.MayHijackDefaultRoute && preferredWifi.RouteWarning is null,
            "strictly lower Wi-Fi metric prevents a warning");
        Check(RndisDetector.Analyze([withoutBestRoute, wifi with { DefaultRouteMetric = 20 }]).Single().MayHijackDefaultRoute,
            "tied IPv4 default metrics trigger a warning");
        Check(RndisDetector.Analyze([withoutBestRoute, wifi with { Status = OperationalStatus.Down }]).Single().MayHijackDefaultRoute,
            "down Wi-Fi does not outrank RNDIS");
        var noGateway = RndisDetector.Analyze([phone with { GatewayAddresses = [IPAddress.Parse("fe80::1")] }]).Single();
        Check(!noGateway.HasDefaultGateway && noGateway.PhoneGatewayIp is null && !noGateway.MayHijackDefaultRoute &&
            noGateway.RouteWarning is null, "no IPv4 gateway means no route warning");

        var ignored = RndisDetector.Analyze([
            phone with { Name = "Hyper-V Virtual Ethernet" },
            phone with { Description = "RNDIS via wireguard" },
            phone with { InterfaceType = NetworkInterfaceType.Loopback },
            phone with { InterfaceType = NetworkInterfaceType.Tunnel },
            phone with { Status = OperationalStatus.Down },
            phone with { UnicastAddresses = phone.UnicastAddresses.Take(3).ToArray() }
        ]);
        Equal(0, ignored.Count, "virtual, loopback, tunnel, down and APIPA-only adapters are ignored");
        Check(RndisDetector.Analyze([phone with { Name = "USB ncm", Description = "Ethernet Adapter" }]).Count == 1,
            "NCM detection matches adapter name without case sensitivity");
        Console.WriteLine("PASS deterministic RNDIS adapter and IPv4 default-route detection");
    }

    private static void CheckRndisPresets()
    {
        const TransportKind rndis = TransportKind.UsbRndis;
        var ultra = AudioPresets.Resolve(new AudioSettings { ActivePreset = "ultra_low_latency" }, rndis);
        Check(ultra is { Codec: "opus", FrameMs: 5, RedDepth: 1 } && ultra.Supports(rndis), "RNDIS ultralow latency");
        Check((ultra with { RedDepth = 2 }).Supports(rndis) && !(ultra with { RedDepth = 3 }).Supports(rndis),
            "RNDIS Opus RED limit");
        Equal(10, AudioPresets.Resolve(new AudioSettings(), rndis).FrameMs, "RNDIS balanced duration");
        var pcm = AudioPresets.Resolve(new AudioSettings { ActivePreset = "uncompressed_pcm" }, rndis);
        Check(pcm is { Codec: "pcm16", FrameMs: 5, RedDepth: 0 } && pcm.Supports(rndis), "RNDIS PCM preset fits UDP");
        Check(!(pcm with { FrameMs = 10 }).Supports(rndis) && !(pcm with { FrameMs = 20 }).Supports(rndis),
            "oversized RNDIS PCM frames are rejected");
        var custom = AudioPresets.Resolve(new AudioSettings
        {
            ActivePreset = "custom", Custom = new CustomAudioProfile(Codec: "pcm16", FrameMs: 10, RedDepthUdp: 2)
        }, rndis);
        Equal(pcm, custom, "custom 10 ms PCM resolves to 5 ms PCM with no RED on RNDIS");
        Console.WriteLine("PASS RNDIS USB preset timings and UDP RED and PCM constraints");
    }

    private static async Task CheckRndisPairingAndTelemetryAsync()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "rndis-" + Guid.NewGuid().ToString("N"));
        string identityPath = Path.Combine(directory, "identity.json");
        string telemetryPath = Path.Combine(directory, "metrics.jsonl");
        const int port = 49162;
        try
        {
            var store = new IdentityStore(identityPath);
            store.Pin("rndis:phone.example:49162", "rndis-fingerprint");
            store.Pin("lan:phone.example:49162", "lan-fingerprint");
            store.Pin("rndis:phone.example:49160", "other-phone-fingerprint");
            await using (var session = new MimiWireClientSession(identityPath, telemetryPath, silentSink: true))
            {
                Check(session.HasSavedPairing(TransportKind.UsbRndis, " PHONE.Example ", port), "normalized RNDIS locator");
                Check(!session.HasSavedPairing(TransportKind.UsbRndis, "PHONE.Example", port + 1), "RNDIS locator includes port");
                await session.RevokePairingAsync(TransportKind.UsbRndis, " PHONE.Example ", port);
                Check(!session.HasSavedPairing(TransportKind.UsbRndis, "phone.example", port) &&
                    store.PinFor("rndis:phone.example:49162") is null, "RNDIS pairing was revoked from the store");
                Check(session.HasSavedPairing(TransportKind.LanUdp, "phone.example", port) &&
                    session.HasSavedPairing(TransportKind.UsbRndis, "phone.example"), "distinct locators remain paired");
            }

            using (var writer = new JsonlTelemetryWriter(telemetryPath))
                writer.Metrics(new SessionSnapshot { TransportKind = TransportKind.UsbRndis, PhoneMedia = StreamFlowState.ActiveAudible });
            var metrics = File.ReadLines(telemetryPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .Single(record => Str(record, "event") == "metrics");
            Equal("usb_rndis", Str(metrics, "transport"), "RNDIS JSONL transport");
        }
        finally
        {
            File.Delete(identityPath);
            File.Delete(telemetryPath);
            if (Directory.Exists(directory))
                Directory.Delete(directory);
        }
        Console.WriteLine("PASS RNDIS pairing locator, lookup, revocation and JSONL transport");
    }

    private static async Task CheckRndisReconnectAsync()
    {
        string telemetryPath = Path.GetTempFileName();
        RndisDetector.AllowLoopbackForTesting = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            CancellationToken ct = timeout.Token;
            using var phoneId = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            await using var session = new MimiWireClientSession(null, telemetryPath, silentSink: true,
                settingsPath: null, ephemeralIdentity: true);
            using var offer = JsonDocument.Parse(session.CreateLanQrOffer(["127.0.0.1"], port));
            string fingerprint = Str(offer.RootElement, "pub_fp_sha256_b64");
            byte[] secret = Convert.FromBase64String(Str(offer.RootElement, "qr_secret_b64"));

            Task connecting = session.ConnectRndisQrAsync("127.0.0.1", port, ct);
            byte[] firstEphemeral;
            using (var peer = await listener.AcceptTcpClientAsync(ct))
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                var stream = peer.GetStream();
                var handshake = (await MockHandshakeAsync(stream, udp, phoneId, PairingMode.Qr, ct, secret, fingerprint))!;
                using var codec = handshake.Codec;
                firstEphemeral = handshake.ClientEphemeral;
                await HandshakeClient.WriteMessageAsync(stream, codec.Encode(FrameType.ControlJson,
                    JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        v = 1, op = "hello", device_id = "406d42d7-53bb-4641-bfb5-25846e7ccc57",
                        device_name = "RNDIS mock phone", platform = "android", app_ver = "3.0.0",
                        capabilities = new[] { "opus", "pcm16", "red" }
                    }), FrameLink.Stream), ct);
                var probe = await udp.ReceiveAsync(ct);
                Equal(FrameResult.Accept, codec.Open(probe.Buffer, FrameLink.Datagram, out var ping), "RNDIS QR UDP probe");
                Equal(FrameType.Ping, ping!.Type, "RNDIS QR UDP binding");
                await ReplyPongAsync(udp, codec, probe.RemoteEndPoint, ping, ct);
                await connecting;
                Check(session.HasSavedPairing(TransportKind.UsbRndis, "127.0.0.1", port), "RNDIS QR pin");
                await session.SetVirtualMicEndpointAsync("test-cable");
                await session.StartPhoneMicAsync(ct: ct);
                var request = await ReadControlAsync(stream, codec, "stream_request", 3, ct);
                Check(request.GetProperty("enabled").GetBoolean(), "mic requested before RNDIS connection dropped");
            }

            var retry = await WaitSnapshotAsync(session, s => s.LinkState == LinkState.Reconnecting, ct);
            Check(retry.StatusMessage.Contains("(1/6)"), "reconnect retry progress");
            Equal(StreamFlowState.Off, retry.PhoneMic, "mic off during RNDIS reconnect");
            var mock = RunMockPhoneAsync(listener, phoneId, PairingMode.PairedResume, Task.CompletedTask, ct);
            var resumed = await WaitSnapshotAsync(session, s => s.LinkState == LinkState.Connected, ct);
            Equal<TransportKind?>(TransportKind.UsbRndis, resumed.TransportKind, "reconnected RNDIS transport");
            Equal(StreamFlowState.Off, resumed.PhoneMic, "mic remains off on reconnected RNDIS session");
            await session.DisconnectAsync();
            var result = await mock.WaitAsync(ct);
            Check(result.CleanDisconnect, "mock RNDIS peer received no mic request on reconnect");
            Check(!firstEphemeral.AsSpan().SequenceEqual(result.ClientEphemeral), "RNDIS reconnect used fresh keys");
        }
        finally
        {
            RndisDetector.AllowLoopbackForTesting = false;
            File.Delete(telemetryPath);
        }
        Console.WriteLine("PASS RNDIS QR over TCP and UDP, paired reconnect with fresh keys and mic off");
    }
}
