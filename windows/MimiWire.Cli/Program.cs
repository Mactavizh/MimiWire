using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using MimiWire.Core.Config;
using MimiWire.Core.Session;

const string usage = """
    MimiWire.Cli --mode adb|lan|rndis|bt [--serial <id>] [--host <ip>] [--port 49160]
                 [--bt-addr <MAC>]
                 [--duration 30] [--auto-sas] [--identity <path>] [--endpoint <id|default>]
                 [--silent-sink] [--jsonl <path>]
                 [--qr-offer-file <path>] [--pc-audio] [--pc-tone]
                 [--pc-mic] [--pc-mic-tone]
                 [--phone-mic] [--mic-endpoint <id>] [--preset <id>] [--switch-preset <id>]

    Without --serial, ADB selects a connected device. Without --host, LAN and RNDIS
    select the sole discovered phone or USB tethering gateway.
    Without --bt-addr, Bluetooth selects the sole paired XT2125-4 or the only paired device.
    --silent-sink consumes decoded audio without opening a Windows output endpoint.
    --auto-sas automatically accepts the Windows side of SAS pairing using an isolated test identity.
    --identity uses a custom identity store path instead of the default user store.
    --qr-offer-file writes a QR v2 offer for LAN or RNDIS and waits for confirmation that the phone is armed.
    --pc-tone enables Stream 2 with a 440 Hz stereo test tone.
    --pc-mic sends the default Windows microphone on Stream 4.
    --pc-mic-tone sends a 440 Hz stereo test tone on Stream 4.
    --phone-mic requests Stream 3. Use an explicit --mic-endpoint or --silent-sink.
    Presets are ultra_low_latency, balanced, hi_fi, uncompressed_pcm, bt_stable and custom.
    --help prints this usage.
    """;
if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(usage);
    return 0;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

try
{
    var options = Options.Parse(args);
    await using var session = new MimiWireClientSession(identityPath: options.Identity, telemetryPath: options.Jsonl,
        silentSink: options.SilentSink, settingsPath: null, ephemeralIdentity: options.AutoSas);
    await session.SetOutputEndpointAsync(options.Endpoint);
    if (options.MicEndpoint is not null)
        await session.SetVirtualMicEndpointAsync(options.MicEndpoint);
    if (options.Preset is { } preset)
        await session.ApplyAudioSettingsAsync(session.GetAudioSettings() with { ActivePreset = preset }, stop.Token);
    Task connecting;
    if (options.Mode == "adb")
    {
        string serial = options.Serial ?? await ChooseAdbAsync(session, stop.Token);
        connecting = session.ConnectAdbAsync(serial, options.AutoSas, stop.Token);
    }
    else if (options.Mode == "bt")
    {
        string address = options.BtAddress ?? await ChooseBluetoothAsync(session, stop.Token);
        connecting = session.ConnectBluetoothAsync(address, options.AutoSas, stop.Token);
    }
    else
    {
        bool rndis = options.Mode == "rndis";
        int port = options.Port ?? 49160;
        string? host = options.Host;
        if (rndis)
        {
            var adapters = await session.DetectRndisAsync(stop.Token);
            foreach (var adapter in adapters)
                if (adapter.RouteWarning is { } warning)
                    Console.Error.WriteLine($"{adapter.AdapterName}: {warning}");
            if (host is null)
            {
                var gateways = adapters.Select(adapter => adapter.PhoneGatewayIp).OfType<string>().Distinct().ToArray();
                host = gateways.Length switch
                {
                    1 => gateways[0],
                    0 => throw new InvalidOperationException("No USB tethering IPv4 gateway was found. Supply --host."),
                    _ => throw new InvalidOperationException("Multiple USB tethering IPv4 gateways were found. Supply --host.")
                };
            }
        }
        else if (host is null)
        {
            var devices = await session.DiscoverLanAsync(stop.Token);
            if (devices.Count != 1)
                throw new InvalidOperationException(devices.Count == 0 ? "No LAN phone replied. Supply --host." :
                    "Multiple LAN phones replied. Supply --host.");
            host = devices[0].Host;
            port = options.Port ?? devices[0].TcpPort;
        }
        if (options.QrOfferFile is { } path)
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up)
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Select(address => address.Address)
                .Where(address => !IPAddress.IsLoopback(address))
                .Select(address => address.ToString()).Distinct();
            string offer = session.CreateLanQrOffer(addresses, port);
            await File.WriteAllTextAsync(path, offer, stop.Token);
            Console.Error.WriteLine($"QR offer written to {Path.GetFullPath(path)}. Import it on the phone and press Enter within 120 seconds.");
            using var arm = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            arm.CancelAfter(TimeSpan.FromSeconds(120));
            string? input;
            try { input = await Console.In.ReadLineAsync(arm.Token); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                throw new TimeoutException("The QR offer expired while waiting for the phone.");
            }
            if (input is null)
                throw new InvalidOperationException("Confirm that the phone imported the offer on standard input.");
            connecting = rndis ? session.ConnectRndisQrAsync(host, port, stop.Token) :
                session.ConnectLanQrAsync(host, port, stop.Token);
        }
        else
            connecting = rndis ? session.ConnectRndisAsync(host, port, options.AutoSas, stop.Token) :
                session.ConnectLanAsync(host, port, options.AutoSas, stop.Token);
    }
    if (!options.AutoSas)
        await ConfirmAsync(session, connecting, stop.Token);
    await connecting;
    SessionSnapshot snapshot;
    try
    {
        snapshot = await RunStreamsAsync(session, options, stop.Token);
    }
    finally
    {
        if (options.PhoneMic) await session.StopPhoneMicAsync();
        await Task.WhenAll(
            options.PcAudio ? session.StopPcAudioAsync() : Task.CompletedTask,
            options.PcMic ? session.StopPcMicAsync() : Task.CompletedTask);
    }
    await session.DisconnectAsync();
    var stats = snapshot.ReceiverStats;
    double plcPct = stats.RxPackets + stats.RxLostPackets == 0 ? 0 :
        100d * stats.PlcFrames / (stats.RxPackets + stats.RxLostPackets);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        rx_packets = stats.RxPackets, underruns = stats.Underruns, plc_pct = plcPct, drift_ppm = stats.DriftPpm,
        actual_buf_ms = stats.ActualBufMs, peak_l_dbfs = Dbfs(snapshot.PeakL), peak_r_dbfs = Dbfs(snapshot.PeakR),
        peer_capture_state = snapshot.PeerCaptureState.ToString(), active_preset = snapshot.ActivePresetId,
        mic_rx_packets = snapshot.MicReceiverStats.RxPackets, phone_mic = snapshot.PhoneMic.ToString(),
        pc_audio = snapshot.PcSystem.ToString(), pc_mic = snapshot.PcMic.ToString()
    }));
    if (snapshot.LinkState == LinkState.Disconnected)
        Console.Error.WriteLine(snapshot.StatusMessage);
    bool mediaPassed = options.PcAudio || options.PhoneMic || options.PcMic || stats.RxPackets > 0;
    bool pcPassed = !options.PcAudio || snapshot.PcSystem is StreamFlowState.ActiveAudible or StreamFlowState.ActiveSilent;
    bool micPassed = !options.PhoneMic || snapshot.MicReceiverStats.RxPackets > 0;
    bool pcMicPassed = !options.PcMic || (options.PcMicTone
        ? snapshot.PcMic == StreamFlowState.ActiveAudible
        : snapshot.PcMic is StreamFlowState.ActiveAudible or StreamFlowState.ActiveSilent);
    return mediaPassed && pcPassed && micPassed && pcMicPassed &&
        snapshot.LinkState is LinkState.Connected or LinkState.Degraded ? 0 : 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static async Task<SessionSnapshot> RunStreamsAsync(MimiWireClientSession session, Options options, CancellationToken ct)
{
    if (options.PcAudio)
        await session.StartPcAudioAsync(options.PcTone, ct);
    if (options.PcMic)
        await session.StartPcMicAsync(options.PcMicTone, ct);
    if (options.PhoneMic)
        await session.StartPhoneMicAsync(ct: ct);

    SessionSnapshot snapshot = session.GetSnapshot();
    var elapsed = Stopwatch.StartNew();
    TimeSpan midpoint = options.Duration / 2;
    string? switchPreset = options.SwitchPreset;
    while (elapsed.Elapsed < options.Duration)
    {
        ct.ThrowIfCancellationRequested();
        TimeSpan target = switchPreset is null ? options.Duration : midpoint;
        TimeSpan until = target - elapsed.Elapsed;
        if (switchPreset is null && until <= TimeSpan.FromMilliseconds(20))
            break;
        if (until > TimeSpan.Zero)
        {
            TimeSpan delay = until < TimeSpan.FromSeconds(1) ? until : TimeSpan.FromSeconds(1);
            if (switchPreset is not null && delay < TimeSpan.FromMilliseconds(20))
                delay = TimeSpan.FromMilliseconds(20);
            await Task.Delay(delay, ct);
        }
        snapshot = session.GetSnapshot();
        if (snapshot.LinkState == LinkState.Disconnected)
            break;
        if (switchPreset is not null && elapsed.Elapsed >= midpoint)
        {
            await session.ApplyAudioSettingsAsync(session.GetAudioSettings() with { ActivePreset = switchPreset }, ct);
            switchPreset = null;
            snapshot = session.GetSnapshot();
        }
        Console.WriteLine(FormattableString.Invariant(
            $"rx={snapshot.ReceiverStats.RxPackets,6}  mic_rx={snapshot.MicReceiverStats.RxPackets,6}  rtt={snapshot.RttMs,7:F2} ms  buf={snapshot.ReceiverStats.ActualBufMs,6:F1} ms  xruns={snapshot.ReceiverStats.Underruns,4}  {snapshot.LinkState} / {snapshot.PeerCaptureState}  PC={snapshot.PcSystem}  Mic={snapshot.PhoneMic}  PcMic={snapshot.PcMic}  preset={snapshot.ActivePresetId}"));
    }
    ct.ThrowIfCancellationRequested();
    return session.GetSnapshot();
}

static double Dbfs(float peak) => peak > 0 ? Math.Max(-120, 20 * Math.Log10(peak)) : -120;

static async Task<string> ChooseAdbAsync(MimiWireClientSession session, CancellationToken ct)
{
    var devices = (await session.ListAdbDevicesAsync(ct)).Where(device => device.IsConnected).ToArray();
    var moto = devices.Where(device => device.Model == "XT2125-4").ToArray();
    if (moto.Length == 1)
        return moto[0].Serial;
    return devices.Length switch
    {
        1 => devices[0].Serial,
        0 => throw new InvalidOperationException("No authorized ADB device is connected."),
        _ => throw new InvalidOperationException("Multiple ADB devices are connected. Supply --serial.")
    };
}

static async Task<string> ChooseBluetoothAsync(MimiWireClientSession session, CancellationToken ct)
{
    var devices = (await session.ListBluetoothDevicesAsync(ct)).Where(device => device.Authenticated)
        .DistinctBy(device => device.Address).ToArray();
    var moto = devices.Where(device => string.Equals(device.Name, "XT2125-4", StringComparison.OrdinalIgnoreCase)).ToArray();
    if (moto.Length == 1)
        return moto[0].Address;
    return devices.Length switch
    {
        1 => devices[0].Address,
        0 => throw new InvalidOperationException("No paired Bluetooth device was found. Supply --bt-addr to choose a device."),
        _ => throw new InvalidOperationException("Multiple Bluetooth devices are paired. Supply --bt-addr.")
    };
}

static async Task ConfirmAsync(MimiWireClientSession session, Task connecting, CancellationToken ct)
{
    while (!connecting.IsCompleted)
    {
        if (session.GetSnapshot().SasCode is { } code)
        {
            Console.Error.WriteLine($"SAS {code}. Confirm the same code on the phone, then type yes to accept.");
            Task<string?> input = Task.Run(Console.ReadLine, ct);
            if (await Task.WhenAny(input, connecting).WaitAsync(ct) == input)
                session.ConfirmSas(string.Equals((await input)?.Trim(), "yes", StringComparison.OrdinalIgnoreCase));
            return;
        }
        await Task.WhenAny(connecting, Task.Delay(50, ct)).WaitAsync(ct);
    }
}

internal sealed record Options(string Mode, string? Serial, string? BtAddress, string? Host, int? Port, TimeSpan Duration,
    bool AutoSas, string? Identity, string? Endpoint, bool SilentSink, string? Jsonl, string? QrOfferFile,
    bool PcAudio, bool PcTone, bool PcMic, bool PcMicTone, bool PhoneMic, string? MicEndpoint, string? Preset, string? SwitchPreset)
{
    internal static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            string? value = null;
            if (name is "--mode" or "--serial" or "--host" or "--port" or "--duration" or "--identity" or "--endpoint" or "--jsonl"
                or "--qr-offer-file" or "--mic-endpoint" or "--preset" or "--switch-preset" or "--bt-addr")
            {
                if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--"))
                    throw new ArgumentException($"Missing value for {name}.");
                value = args[i];
            }
            else if (name is not ("--auto-sas" or "--silent-sink" or "--pc-audio" or "--pc-tone" or "--pc-mic" or
                "--pc-mic-tone" or "--phone-mic"))
                throw new ArgumentException($"Unrecognized argument {name}. See --help.");
            if (!values.TryAdd(name, value))
                throw new ArgumentException($"Duplicate argument {name}.");
        }

        string? mode = values.GetValueOrDefault("--mode");
        if (mode is not ("adb" or "lan" or "rndis" or "bt"))
            throw new ArgumentException("Supply --mode adb, --mode lan, --mode rndis or --mode bt. See --help.");
        int? port = values.TryGetValue("--port", out string? p) ? ReadPositive("--port", p, 65535) : null;
        int seconds = values.TryGetValue("--duration", out string? d) ? ReadPositive("--duration", d, int.MaxValue) : 30;
        if ((mode is "adb" or "bt" && (port is not null || values.ContainsKey("--host"))) ||
            (mode != "adb" && values.ContainsKey("--serial")))
            throw new ArgumentException("--serial applies to ADB. --host and --port apply to LAN and RNDIS.");
        string? btAddress = values.GetValueOrDefault("--bt-addr");
        if (btAddress is not null && mode != "bt")
            throw new ArgumentException("--bt-addr requires --mode bt.");
        string? identity = values.GetValueOrDefault("--identity");
        bool autoSas = values.ContainsKey("--auto-sas");
        if (autoSas && identity is not null)
            throw new ArgumentException("--auto-sas always uses an in-memory ephemeral identity and cannot be combined with --identity.");
        string? qr = values.GetValueOrDefault("--qr-offer-file");
        if (qr is not null && mode is ("adb" or "bt"))
            throw new ArgumentException("--qr-offer-file requires --mode lan or --mode rndis.");
        bool phoneMic = values.ContainsKey("--phone-mic");
        bool silent = values.ContainsKey("--silent-sink");
        string? micEndpoint = values.GetValueOrDefault("--mic-endpoint");
        if (phoneMic && micEndpoint is null && !silent)
            throw new ArgumentException("--phone-mic requires --mic-endpoint or --silent-sink.");
        string? preset = ReadPreset(values, "--preset");
        string? switchPreset = ReadPreset(values, "--switch-preset");
        bool tone = values.ContainsKey("--pc-tone");
        bool pcMicTone = values.ContainsKey("--pc-mic-tone");
        return new Options(mode, values.GetValueOrDefault("--serial"), btAddress, values.GetValueOrDefault("--host"), port,
            TimeSpan.FromSeconds(seconds), autoSas, identity,
            values.GetValueOrDefault("--endpoint"),
            silent, values.GetValueOrDefault("--jsonl"), qr, tone || values.ContainsKey("--pc-audio"),
            tone, pcMicTone || values.ContainsKey("--pc-mic"), pcMicTone, phoneMic, micEndpoint, preset, switchPreset);
    }

    private static string? ReadPreset(Dictionary<string, string?> values, string option)
    {
        string? value = values.GetValueOrDefault(option);
        if (value is not (null or "custom") && !AudioPresets.All.ContainsKey(value))
            throw new ArgumentException($"Unknown preset '{value}'.");
        return value;
    }

    private static int ReadPositive(string option, string? value, int maximum) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
        number > 0 && number <= maximum ? number : throw new ArgumentException($"Invalid value for {option}.");
}
