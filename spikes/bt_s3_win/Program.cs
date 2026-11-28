using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

internal static class Program
{
    private static readonly Guid ServiceId = new("7b5c9f10-4d3a-4e82-9a1b-6c8f3e2d1a09");
    private const int PayloadBytes = 280;
    private const int FramesPerSecond = 50;
    private const int MaxDurationSeconds = 3600;
    private const double FrameMs = 1000.0 / FramesPerSecond;
    private static readonly long DeadlineTicks = Stopwatch.Frequency * 60 / 1000;

    private static int Main(string[] args)
    {
        const string usage = """
            BtS3Probe --bt-addr 02:00:00:00:00:B4 [--duration 60]
                      [--mode unidirectional|bidirectional] [--out s3_report.json]
            """;
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(usage);
            return 0;
        }

        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            Console.Error.WriteLine(usage);
            return 2;
        }

        var stats = new Statistics();
        try
        {
            using var socket = new BluetoothSocket();
            long connectAt = Stopwatch.GetTimestamp();
            try
            {
                socket.Connect(options.Address, ServiceId);
                stats.Connected = true;
            }
            finally
            {
                stats.ConnectSdpMs = Stopwatch.GetElapsedTime(connectAt).TotalMilliseconds;
            }
            socket.EnableNonBlockingIo();
            Run(socket, options, stats);
        }
        catch (Exception error) when (error is Win32Exception or IOException)
        {
            stats.StopReason = "socket_error";
            stats.Error = error.Message;
        }

        try
        {
            string path = Path.GetFullPath(options.Output);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(stats.Report(options), new JsonSerializerOptions
            {
                WriteIndented = true
            }) + Environment.NewLine);
            Console.WriteLine(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        if (stats.Error is null)
            return 0;
        Console.Error.WriteLine(stats.Error);
        return 1;
    }

    private static void Run(BluetoothSocket socket, Options options, Statistics stats)
    {
        using var stop = new CancellationTokenSource();
        using var queue = new BlockingCollection<ScheduledFrame>(16);
        object endLock = new();
        long start = Stopwatch.GetTimestamp();
        ConsoleCancelEventHandler interrupt = (_, e) =>
        {
            e.Cancel = true;
            End("interrupted");
        };
        Console.CancelKeyPress += interrupt;
        using var timer = new Timer(_ => End("duration_elapsed"), null,
            TimeSpan.FromSeconds(options.Duration), Timeout.InfiniteTimeSpan);

        try
        {
            Task reader = Worker(() =>
            {
                ReadFrames(socket, stats, stop.Token);
                End("peer_disconnected");
            });
            if (options.Bidirectional)
            {
                Task writer = Worker(() => WriteFrames(socket, queue, stats, stop.Token));
                Task producer = Worker(() => ProduceFrames(queue, options.Duration, start, stats, stop.Token));
                Task.WaitAll(reader, writer, producer);
            }
            else
            {
                reader.GetAwaiter().GetResult();
            }
        }
        finally
        {
            Console.CancelKeyPress -= interrupt;
            stats.ElapsedMs = Stopwatch.GetElapsedTime(start, stats.EndedAt).TotalMilliseconds;
        }

        void End(string reason, string? error = null)
        {
            lock (endLock)
            {
                if (stats.EndedAt != 0)
                    return;
                stats.EndedAt = Stopwatch.GetTimestamp();
                stats.StopReason = reason;
                stats.Error = error;
                stop.Cancel();
            }
        }

        Task Worker(Action action) => Task.Factory.StartNew(() =>
        {
            try
            {
                action();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Win32Exception error) when (error.NativeErrorCode is 10053 or 10054 or 10101)
            {
                End("peer_disconnected");
            }
            catch (Exception error) when (error is Win32Exception or IOException)
            {
                End("socket_error", error.Message);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static void ReadFrames(BluetoothSocket socket, Statistics stats, CancellationToken token)
    {
        Span<byte> prefix = stackalloc byte[2];
        byte[] payload = new byte[ushort.MaxValue];
        uint expectedSequence = 0;
        long lastReceivedAt = 0;

        while (socket.ReadExactly(prefix, token, allowEof: true))
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(prefix);
            if (length == 0)
                throw new IOException("Empty RFCOMM frame.");
            socket.ReadExactly(payload.AsSpan(0, length), token);
            if (length != PayloadBytes)
            {
                stats.ControlFrames++;
                continue;
            }

            long receivedAt = Stopwatch.GetTimestamp();
            if (lastReceivedAt != 0)
                stats.Intervals.Add(Stopwatch.GetElapsedTime(lastReceivedAt, receivedAt).TotalMilliseconds);
            lastReceivedAt = receivedAt;

            uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            uint delta = unchecked(sequence - expectedSequence);
            if (delta < 0x80000000u)
            {
                stats.SequenceGaps += delta;
                expectedSequence = unchecked(sequence + 1);
            }
            else
            {
                stats.OutOfOrderFrames++;
            }
            stats.ReceivedFrames++;
        }
    }

    private static void ProduceFrames(BlockingCollection<ScheduledFrame> queue, int seconds, long start,
        Statistics stats, CancellationToken token)
    {
        for (uint sequence = 0; sequence < seconds * FramesPerSecond; sequence++)
        {
            long scheduledAt = start + sequence * Stopwatch.Frequency / FramesPerSecond;
            long due = scheduledAt + DeadlineTicks;
            while (Stopwatch.GetTimestamp() < scheduledAt)
            {
                // Windows wait granularity can exceed a frame interval. Leave the last millisecond to SpinWait.
                double remainingMs = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), scheduledAt).TotalMilliseconds;
                if (remainingMs > 2)
                    token.WaitHandle.WaitOne(1);
                else
                    Thread.SpinWait(64);
                token.ThrowIfCancellationRequested();
            }

            double untilDeadlineMs = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due).TotalMilliseconds;
            if (untilDeadlineMs < 0 || !queue.TryAdd(new ScheduledFrame(sequence, due), (int)Math.Ceiling(untilDeadlineMs), token))
                Interlocked.Increment(ref stats.Expired);
        }
        queue.CompleteAdding();
    }

    private static void WriteFrames(BluetoothSocket socket, BlockingCollection<ScheduledFrame> queue,
        Statistics stats, CancellationToken token)
    {
        Span<byte> frame = stackalloc byte[2 + PayloadBytes];
        frame.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(frame, PayloadBytes);

        foreach (ScheduledFrame item in queue.GetConsumingEnumerable(token))
        {
            long writeAt = Stopwatch.GetTimestamp();
            if (writeAt > item.Deadline)
            {
                Interlocked.Increment(ref stats.Expired);
                continue;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(frame[2..], item.Sequence);
            ulong monoUs = (ulong)((Int128)writeAt * 1_000_000 / Stopwatch.Frequency);
            BinaryPrimitives.WriteUInt64LittleEndian(frame[6..], monoUs);
            socket.WriteAll(frame, token);
            stats.WriteTimes.Add(Stopwatch.GetElapsedTime(writeAt).TotalMilliseconds);
        }
    }

    private readonly record struct ScheduledFrame(uint Sequence, long Deadline);

    private sealed class Statistics
    {
        public bool Connected;
        public double? ConnectSdpMs;
        public long EndedAt;
        public double ElapsedMs;
        public string? StopReason;
        public string? Error;
        public long ReceivedFrames;
        public long SequenceGaps;
        public long OutOfOrderFrames;
        public long ControlFrames;
        public long Expired;
        public readonly List<double> Intervals = [];
        public readonly List<double> WriteTimes = [];

        public object Report(Options options)
        {
            double[] jitter = Intervals.Select(interval => Math.Abs(interval - FrameMs)).Order().ToArray();
            Intervals.Sort();
            WriteTimes.Sort();
            return new
            {
                bt_addr = options.AddressText,
                service_uuid = ServiceId,
                mode = options.Bidirectional ? "bidirectional" : "unidirectional",
                duration_s = options.Duration,
                connected = Connected,
                connect_sdp_ms = ConnectSdpMs,
                elapsed_ms = ElapsedMs,
                stop_reason = StopReason,
                error = Error,
                received_frames = ReceivedFrames,
                sequence_gaps = SequenceGaps,
                out_of_order_frames = OutOfOrderFrames,
                control_frames = ControlFrames,
                inter_arrival_p50_ms = Percentile(Intervals, 0.50),
                inter_arrival_p95_ms = Percentile(Intervals, 0.95),
                inter_arrival_p99_ms = Percentile(Intervals, 0.99),
                jitter_p50_ms = Percentile(jitter, 0.50),
                jitter_p95_ms = Percentile(jitter, 0.95),
                jitter_p99_ms = Percentile(jitter, 0.99),
                max_gap_ms = Percentile(Intervals, 1),
                tx_frames = WriteTimes.Count,
                write_block_p50_ms = Percentile(WriteTimes, 0.50),
                write_block_p95_ms = Percentile(WriteTimes, 0.95),
                write_block_p99_ms = Percentile(WriteTimes, 0.99),
                tx_dropped_expired = Expired
            };
        }

        private static double? Percentile(IReadOnlyList<double> sorted, double p) =>
            sorted.Count == 0 ? null : sorted[(int)Math.Ceiling(p * sorted.Count) - 1];
    }

    private sealed record Options(ulong Address, string AddressText, int Duration, bool Bidirectional, string Output)
    {
        public static Options Parse(string[] args)
        {
            string? addressText = null;
            ulong address = 0;
            int duration = 60;
            bool bidirectional = false;
            string output = "s3_report.json";

            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for {args[i]}.");
                string value = args[i + 1];
                switch (args[i])
                {
                    case "--bt-addr":
                        string[] octets = value.Split(':');
                        if (octets.Length != 6 || octets.Any(octet => octet.Length != 2) ||
                            !ulong.TryParse(string.Concat(octets), NumberStyles.AllowHexSpecifier,
                                CultureInfo.InvariantCulture, out address))
                            throw new ArgumentException("--bt-addr must contain six colon-separated hex octets.");
                        addressText = value.ToUpperInvariant();
                        break;
                    case "--duration":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out duration) ||
                            duration is < 1 or > MaxDurationSeconds)
                            throw new ArgumentException($"--duration must be 1–{MaxDurationSeconds} seconds.");
                        break;
                    case "--mode":
                        bidirectional = value switch
                        {
                            "unidirectional" => false,
                            "bidirectional" => true,
                            _ => throw new ArgumentException("Invalid --mode.")
                        };
                        break;
                    case "--out":
                        output = value;
                        break;
                    default:
                        throw new ArgumentException($"Unknown option {args[i]}.");
                }
            }

            return new Options(address, addressText ?? throw new ArgumentException("Missing --bt-addr."),
                duration, bidirectional, output);
        }
    }
}
