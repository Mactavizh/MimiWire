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

    private static bool IsActive(StreamFlowState state) =>
        state is StreamFlowState.Starting or StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible;

    internal void Metrics(SessionSnapshot s)
    {
        if (IsActive(s.PhoneMedia))
            WriteStreamMetrics(s, 1, s.PhoneMediaConfig?.ConfigEpoch ?? s.ConfigEpoch, s.ReceiverStats, s.PeakL, s.PeakR);
        if (IsActive(s.PcSystem))
            WriteStreamMetrics(s, 2, s.PcAudioConfig?.ConfigEpoch ?? 0, new Native.MwReceiverStats { ResampleRatio = 1.0 }, s.PcPeakL, s.PcPeakR);
        if (IsActive(s.PhoneMic))
            WriteStreamMetrics(s, 3, s.PhoneMicConfig?.ConfigEpoch ?? 0, s.MicReceiverStats, s.MicPeakL, s.MicPeakR);
        if (IsActive(s.PcMic))
            WriteStreamMetrics(s, 4, s.PcMicConfig?.ConfigEpoch ?? 0, new Native.MwReceiverStats { ResampleRatio = 1.0 },
                s.PcMicPeakL, s.PcMicPeakR);
    }

    private void WriteStreamMetrics(SessionSnapshot s, int streamId, byte cfgEpoch, Native.MwReceiverStats stats, float peakL, float peakR)
    {
        Write(new
        {
            ts_utc = Utc(), side = "pc", @event = "metrics", session_id = s.SessionId,
            transport = s.TransportKind switch
            {
                TransportKind.LanUdp => "lan_udp",
                TransportKind.UsbRndis => "usb_rndis",
                TransportKind.BtRfcomm => "bt_rfcomm",
                _ => "usb_adb"
            },
            stream_id = streamId, cfg_epoch = cfgEpoch, rtt_ms = s.RttMs, jitter_ms = stats.JitterMs,
            target_buf_ms = stats.TargetBufMs, actual_buf_ms = stats.ActualBufMs, drift_ppm = stats.DriftPpm,
            resample_ratio = stats.ResampleRatio, rx_packets = stats.RxPackets, rx_late_packets = stats.RxLatePackets,
            rx_lost_packets = stats.RxLostPackets, red_recovered = stats.RedRecovered, plc_frames = stats.PlcFrames,
            underruns = stats.Underruns, overruns = stats.Overruns, tx_dropped_expired = s.TxDroppedExpired,
            tx_write_block_p99_ms = s.TxWriteBlockP99Ms, auth_failures = s.AuthFailures, replays_dropped = s.ReplaysDropped,
            peak_l_dbfs = Dbfs(peakL), peak_r_dbfs = Dbfs(peakR)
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
