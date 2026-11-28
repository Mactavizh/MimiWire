using System.Globalization;
using System.Text.Json;
using MimiWire.Core.Session;

const string usage = """
    MimiWire.Cli --mode adb|lan [--serial <id>] [--host <ip>] [--port 49160]
                 [--duration 30] [--auto-sas] [--endpoint <id|default>]
                 [--silent-sink] [--jsonl <path>]

    Selects the only connected ADB device or discovered LAN phone if omitted.
    --silent-sink consumes decoded audio without opening a Windows output endpoint.
    --auto-sas automatically accepts the Windows side of SAS pairing.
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
    await using var session = new MimiWireClientSession(telemetryPath: options.Jsonl, silentSink: options.SilentSink);
    await session.SetOutputEndpointAsync(options.Endpoint);
    Task connecting;
    if (options.Mode == "adb")
    {
        string serial = options.Serial ?? await ChooseAdbAsync(session, stop.Token);
        connecting = session.ConnectAdbAsync(serial, options.AutoSas, stop.Token);
    }
    else
    {
        int port = options.Port ?? 49160;
        string? host = options.Host;
        if (host is null)
        {
            var devices = await session.DiscoverLanAsync(stop.Token);
            if (devices.Count != 1)
                throw new InvalidOperationException(devices.Count == 0 ? "No LAN phone replied. Supply --host." :
                    "Multiple LAN phones replied. Supply --host.");
            host = devices[0].Host;
            port = options.Port ?? devices[0].TcpPort;
        }
        connecting = session.ConnectLanAsync(host, port, options.AutoSas, stop.Token);
    }
    if (!options.AutoSas)
        await ConfirmAsync(session, connecting, stop.Token);
    await connecting;

    SessionSnapshot snapshot = session.GetSnapshot();
    DateTime start = DateTime.UtcNow;
    using var ticker = new PeriodicTimer(TimeSpan.FromSeconds(1));
    while (!stop.IsCancellationRequested && DateTime.UtcNow - start < options.Duration)
    {
        if (!await ticker.WaitForNextTickAsync(stop.Token))
            break;
        snapshot = session.GetSnapshot();
        Console.WriteLine(FormattableString.Invariant(
            $"rx={snapshot.ReceiverStats.RxPackets,6}  rtt={snapshot.RttMs,7:F2} ms  buf={snapshot.ReceiverStats.ActualBufMs,6:F1} ms  xruns={snapshot.ReceiverStats.Underruns,4}  {snapshot.LinkState} / {snapshot.PeerCaptureState}"));
        if (snapshot.LinkState == LinkState.Disconnected)
            break;
    }
    snapshot = session.GetSnapshot();
    await session.DisconnectAsync();
    var stats = snapshot.ReceiverStats;
    double plcPct = stats.RxPackets + stats.RxLostPackets == 0 ? 0 :
        100d * stats.PlcFrames / (stats.RxPackets + stats.RxLostPackets);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        rx_packets = stats.RxPackets, underruns = stats.Underruns, plc_pct = plcPct, drift_ppm = stats.DriftPpm,
        actual_buf_ms = stats.ActualBufMs, peak_l_dbfs = Dbfs(snapshot.PeakL), peak_r_dbfs = Dbfs(snapshot.PeakR),
        peer_capture_state = snapshot.PeerCaptureState.ToString()
    }));
    if (snapshot.LinkState == LinkState.Disconnected)
        Console.Error.WriteLine(snapshot.StatusMessage);
    return stats.RxPackets > 0 && snapshot.LinkState is LinkState.Connected or LinkState.Degraded ? 0 : 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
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

internal sealed record Options(string Mode, string? Serial, string? Host, int? Port, TimeSpan Duration,
    bool AutoSas, string? Endpoint, bool SilentSink, string? Jsonl)
{
    internal static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            string? value = null;
            if (name is "--mode" or "--serial" or "--host" or "--port" or "--duration" or "--endpoint" or "--jsonl")
            {
                if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--"))
                    throw new ArgumentException($"Missing value for {name}.");
                value = args[i];
            }
            else if (name is not ("--auto-sas" or "--silent-sink"))
                throw new ArgumentException($"Unrecognized argument {name}. See --help.");
            if (!values.TryAdd(name, value))
                throw new ArgumentException($"Duplicate argument {name}.");
        }

        string? mode = values.GetValueOrDefault("--mode");
        if (mode is not ("adb" or "lan"))
            throw new ArgumentException("Supply --mode adb or --mode lan. See --help.");
        int? port = values.TryGetValue("--port", out string? p) ? ReadPositive("--port", p, 65535) : null;
        int seconds = values.TryGetValue("--duration", out string? d) ? ReadPositive("--duration", d, int.MaxValue) : 30;
        if ((mode == "adb" && (port is not null || values.ContainsKey("--host"))) ||
            (mode == "lan" && values.ContainsKey("--serial")))
            throw new ArgumentException("--serial applies to ADB. --host and --port apply to LAN.");
        return new Options(mode, values.GetValueOrDefault("--serial"), values.GetValueOrDefault("--host"), port,
            TimeSpan.FromSeconds(seconds), values.ContainsKey("--auto-sas"), values.GetValueOrDefault("--endpoint"),
            values.ContainsKey("--silent-sink"), values.GetValueOrDefault("--jsonl"));
    }

    private static int ReadPositive(string option, string? value, int maximum) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
        number > 0 && number <= maximum ? number : throw new ArgumentException($"Invalid value for {option}.");
}
