using System.Globalization;
using System.Text.Json;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Telemetry;

internal sealed class JsonlTelemetryWriter : IDisposable
{
    private readonly StreamWriter _writer;

    internal JsonlTelemetryWriter(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };
    }

    private static string Utc() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal static double Dbfs(float peak) => peak > 0 ? Math.Max(-120, 20 * Math.Log10(peak)) : -120;

    internal void Metrics(SessionSnapshot s)
    {
        var stats = s.ReceiverStats;
        Write(new
        {
            ts_utc = Utc(), side = "pc", @event = "metrics", session_id = s.SessionId,
            transport = s.TransportKind == TransportKind.LanUdp ? "lan_udp" : "usb_adb",
            stream_id = 1, cfg_epoch = s.ConfigEpoch, rtt_ms = s.RttMs, jitter_ms = stats.JitterMs,
            target_buf_ms = stats.TargetBufMs, actual_buf_ms = stats.ActualBufMs, drift_ppm = stats.DriftPpm,
            resample_ratio = stats.ResampleRatio, rx_packets = stats.RxPackets, rx_late_packets = stats.RxLatePackets,
            rx_lost_packets = stats.RxLostPackets, red_recovered = stats.RedRecovered, plc_frames = stats.PlcFrames,
            underruns = stats.Underruns, overruns = stats.Overruns, tx_dropped_expired = s.TxDroppedExpired,
            tx_write_block_p99_ms = s.TxWriteBlockP99Ms, auth_failures = s.AuthFailures, replays_dropped = s.ReplaysDropped,
            peak_l_dbfs = Dbfs(s.PeakL), peak_r_dbfs = Dbfs(s.PeakR)
        });
    }

    internal void Transition<T>(string category, T from, T to, string detail) where T : struct, Enum
    {
        if (!EqualityComparer<T>.Default.Equals(from, to))
            Write(new { ts_utc = Utc(), side = "pc", @event = "state_change", category,
                from = from.ToString(), to = to.ToString(), detail });
    }

    private void Write<T>(T value) => _writer.WriteLine(JsonSerializer.Serialize(value));
    public void Dispose() => _writer.Dispose();
}
