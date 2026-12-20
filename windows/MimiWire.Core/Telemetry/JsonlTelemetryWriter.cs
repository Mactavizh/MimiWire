using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Telemetry;

internal sealed class JsonlTelemetryWriter : IDisposable, IAsyncDisposable
{
    private readonly Channel<object> _queue;
    internal Task Completion { get; }
    private volatile bool _aborted;
    private long _dropped;

    internal long DroppedCount => Interlocked.Read(ref _dropped);

    internal JsonlTelemetryWriter(string path, int capacity = 1024, long maxBytes = 8 * 1024 * 1024,
        Func<string, Stream>? openStream = null, Task? consumerStart = null)
    {
        // Wait mode makes TryWrite return false on overflow. Producers never wait for space.
        _queue = Channel.CreateBounded<object>(new BoundedChannelOptions(capacity)
        {
            // A timed-out disposer also drains the queue.
            SingleReader = false, FullMode = BoundedChannelFullMode.Wait
        });
        Completion = Task.Run(() => ConsumeAsync(path, maxBytes, openStream ?? OpenFile, consumerStart));
    }

    private static Stream OpenFile(string path) =>
        new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 0);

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

    private void Write(object value)
    {
        if (!_queue.Writer.TryWrite(value))
            Interlocked.Increment(ref _dropped);
    }

    private async Task ConsumeAsync(string path, long maxBytes, Func<string, Stream> openStream, Task? consumerStart)
    {
        Stream? stream = null;
        Stream Open()
        {
            ObjectDisposedException.ThrowIf(_aborted, this);
            return openStream(path);
        }

        bool writing = false;
        try
        {
            if (consumerStart is not null) await consumerStart.ConfigureAwait(false);
            path = Path.GetFullPath(path);
            ObjectDisposedException.ThrowIf(_aborted, this);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            stream = Open();
            long size = stream.CanSeek ? stream.Length : 0;
            await foreach (var record in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                writing = true;
                ObjectDisposedException.ThrowIf(_aborted, this);
                byte[] line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record) + "\n");
                if (line.Length > maxBytes)
                {
                    Interlocked.Increment(ref _dropped);
                    writing = false;
                    continue;
                }
                if (size > maxBytes - line.Length)
                {
                    var previous = stream;
                    stream = null;
                    previous.Dispose();
                    ObjectDisposedException.ThrowIf(_aborted, this);
                    File.Move(path, path + ".1", overwrite: true);
                    stream = Open();
                    size = 0;
                }
                stream.Write(line, 0, line.Length);
                stream.Flush();
                size += line.Length;
                writing = false;
            }
        }
        catch (Exception)
        {
            // Close admission first, then account for the failed record and any accepted backlog.
            _queue.Writer.TryComplete();
            if (writing) Interlocked.Increment(ref _dropped);
            DropBacklog();
        }
        finally
        {
            // Only the consumer closes the stream, never concurrently with Write or Flush.
            try { stream?.Dispose(); }
            catch (Exception) { }
        }
    }

    private void DropBacklog()
    {
        while (_queue.Reader.TryRead(out _)) Interlocked.Increment(ref _dropped);
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await Completion.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _aborted = true;
            DropBacklog();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
