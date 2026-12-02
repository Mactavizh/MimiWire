using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Channels;
using MimiWire.Core.Protocol;

namespace MimiWire.Core.Transport;

public enum TransportKind { LanUdp, UsbAdb, BtRfcomm, UsbRndis }

internal static class MonotonicClock
{
    internal static ulong NowUs => (ulong)((UInt128)(ulong)Stopwatch.GetTimestamp() * 1_000_000 /
        (ulong)Stopwatch.Frequency);
}

internal abstract class MediaTransport(Stream stream, IDisposable owner, ulong mediaDeadlineUs = 30_000) : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<QueuedFrame> _control = MakeQueue(32);
    private readonly Channel<QueuedFrame> _media = MakeQueue(16);
    private readonly Channel<QueuedFrame> _datagramMedia = MakeQueue(16);
    private readonly SemaphoreSlim _queued = new(0);
    private readonly double[] _writeMs = new double[128];
    private readonly ulong[] _expiryTimes = new ulong[5];
    private int _writeCount;
    private int _expiryIndex;
    private long _expired;
    private long _backpressureSinceUs;
    private Task? _running;
    private int _disposed;

    private readonly record struct QueuedFrame(byte[] Wire, ulong DeadlineUs, TaskCompletionSource? Written);

    protected MediaTransport(TcpClient tcp) : this(tcp.GetStream(), tcp, 30_000) { }

    internal Stream Stream { get; } = stream;
    internal ulong MediaDeadlineUs { get; } = mediaDeadlineUs;
    internal virtual FrameLink KeepaliveLink => FrameLink.Stream;
    protected virtual Socket? DatagramSocket => null;
    internal virtual void OpenDatagram(ushort port) { }
    internal long Expired => Interlocked.Read(ref _expired);
    internal bool Backpressured
    {
        get
        {
            long since = Interlocked.Read(ref _backpressureSinceUs);
            return since != 0 && (long)MonotonicClock.NowUs - since < 2_000_000;
        }
    }

    internal double WriteBlockP99Ms
    {
        get
        {
            lock (_writeMs)
            {
                int count = Math.Min(_writeCount, _writeMs.Length);
                if (count == 0)
                    return 0;
                var copy = _writeMs.AsSpan(0, count).ToArray();
                Array.Sort(copy);
                return copy[(int)Math.Ceiling(count * .99) - 1];
            }
        }
    }

    private static Channel<QueuedFrame> MakeQueue(int capacity) => Channel.CreateBounded<QueuedFrame>(
        new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    internal bool TryEnqueue(byte[] wire, ulong deadlineUs, bool isControl, TaskCompletionSource? written = null)
    {
        if (!(isControl ? _control : _media).Writer.TryWrite(new QueuedFrame(wire, deadlineUs, written)))
            return false;
        _queued.Release();
        return true;
    }

    internal void EnqueueMedia(byte[] wire, ulong deadlineUs, TaskCompletionSource? written = null)
    {
        bool accepted = KeepaliveLink == FrameLink.Datagram
            ? _datagramMedia.Writer.TryWrite(new QueuedFrame(wire, deadlineUs, written))
            : TryEnqueue(wire, deadlineUs, isControl: false, written);
        if (!accepted)
        {
            RecordMediaDrop(MonotonicClock.NowUs);
            written?.TrySetCanceled();
        }
    }

    private void RecordMediaDrop(ulong now)
    {
        Interlocked.Increment(ref _expired);
        lock (_expiryTimes)
        {
            if (_expiryTimes[_expiryIndex] != 0 && now - _expiryTimes[_expiryIndex] <= 2_000_000)
                Interlocked.Exchange(ref _backpressureSinceUs, (long)now);
            _expiryTimes[_expiryIndex] = now;
            _expiryIndex = (_expiryIndex + 1) % _expiryTimes.Length;
        }
    }

    internal async ValueTask SendDatagramAsync(byte[] wire, CancellationToken ct)
    {
        if (wire.Length > FrameCodec.DatagramBudget + FrameCodec.Overhead)
            throw new InvalidDataException("UDP frame exceeds the datagram limit.");
        if (await DatagramSocket!.SendAsync(wire, SocketFlags.None, ct).ConfigureAwait(false) != wire.Length)
            throw new IOException("Incomplete UDP write.");
    }

    internal Task Run(Func<FrameLink, byte[], CancellationToken, ValueTask> received)
    {
        _running = RunAsync(received);
        return _running;
    }

    private async Task RunAsync(Func<FrameLink, byte[], CancellationToken, ValueTask> received)
    {
        CancellationToken ct = _lifetime.Token;
        Task writer = StartWriter(ct);
        Task[] tasks = DatagramSocket is null
            ? [writer, ReadStreamAsync(received, ct)]
            : [writer, ReadStreamAsync(received, ct), ReadDatagramsAsync(received, ct), WriteDatagramsAsync(ct)];
        Task ended = await Task.WhenAny(tasks).ConfigureAwait(false);
        try { await ended.ConfigureAwait(false); }
        finally
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ReadStreamAsync(Func<FrameLink, byte[], CancellationToken, ValueTask> receive,
        CancellationToken ct)
    {
        var reader = new StreamFrameReader();
        var buffer = new byte[8192];
        var frames = new List<byte[]>();
        Action<byte[]> dispatch = frames.Add;
        while (true)
        {
            int read = await Stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                reader.Complete();
                throw new EndOfStreamException("Phone closed the stream link.");
            }
            reader.Feed(buffer.AsSpan(0, read), dispatch);
            foreach (byte[] frame in frames)
                await receive(FrameLink.Stream, frame, ct).ConfigureAwait(false);
            frames.Clear();
        }
    }

    private Task StartWriter(CancellationToken ct)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new Thread(() =>
        {
            try { WriteStream(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { completed.TrySetCanceled(ct); }
            catch (Exception ex) { completed.TrySetException(ex); }
        }) { IsBackground = true, Name = "MimiWire stream writer" };
        writer.Start();
        return completed.Task;
    }

    private void WriteStream(CancellationToken ct)
    {
        var buffer = new byte[FrameCodec.StreamBudget + FrameCodec.Overhead + 2];
        while (true)
        {
            _queued.Wait(ct);
            bool control = _control.Reader.TryRead(out QueuedFrame frame);
            if (!control && !_media.Reader.TryRead(out frame))
                continue;
            ulong now = MonotonicClock.NowUs;
            if (!control && now > frame.DeadlineUs)
            {
                RecordMediaDrop(now);
                frame.Written?.TrySetCanceled();
                continue;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)frame.Wire.Length);
            frame.Wire.CopyTo(buffer, 2);
            long start = Stopwatch.GetTimestamp();
            try
            {
                if (!control && Stream is BluetoothRfcommStream btStream)
                {
                    if (!btStream.TryWriteWithDeadline(buffer.AsSpan(0, frame.Wire.Length + 2), frame.DeadlineUs, ct))
                    {
                        RecordMediaDrop(MonotonicClock.NowUs);
                        frame.Written?.TrySetCanceled();
                        continue;
                    }
                }
                else
                {
                    Stream.WriteAsync(buffer.AsMemory(0, frame.Wire.Length + 2), ct).AsTask().GetAwaiter().GetResult();
                }
                frame.Written?.TrySetResult();
            }
            catch
            {
                frame.Written?.TrySetCanceled();
                throw;
            }
            lock (_writeMs)
            {
                _writeMs[_writeCount % _writeMs.Length] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                _writeCount = _writeCount == int.MaxValue ? _writeMs.Length : _writeCount + 1;
            }
        }
    }

    private async Task WriteDatagramsAsync(CancellationToken ct)
    {
        await foreach (var frame in _datagramMedia.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            ulong now = MonotonicClock.NowUs;
            if (now >= frame.DeadlineUs)
            {
                RecordMediaDrop(now);
                frame.Written?.TrySetCanceled();
                continue;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMicroseconds(frame.DeadlineUs - now));
            try
            {
                await SendDatagramAsync(frame.Wire, deadline.Token).ConfigureAwait(false);
                frame.Written?.TrySetResult();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                RecordMediaDrop(MonotonicClock.NowUs);
                frame.Written?.TrySetCanceled();
            }
            catch
            {
                frame.Written?.TrySetCanceled();
                throw;
            }
        }
    }

    private async Task ReadDatagramsAsync(Func<FrameLink, byte[], CancellationToken, ValueTask> receive,
        CancellationToken ct)
    {
        int limit = FrameCodec.DatagramBudget + FrameCodec.Overhead;
        var buffer = new byte[limit + 1];
        while (true)
        {
            int count;
            try { count = await DatagramSocket!.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize) { continue; }
            if (count is >= FrameCodec.Overhead && count <= limit)
                await receive(FrameLink.Datagram, buffer.AsSpan(0, count).ToArray(), ct).ConfigureAwait(false);
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _control.Writer.TryComplete();
        _media.Writer.TryComplete();
        _datagramMedia.Writer.TryComplete();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        DatagramSocket?.Dispose();
        owner.Dispose();
        if (_running is not null)
            await _running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        CancelPending(_control);
        CancelPending(_media);
        CancelPending(_datagramMedia);
        _queued.Dispose();
        _lifetime.Dispose();
    }

    private static void CancelPending(Channel<QueuedFrame> queue)
    {
        while (queue.Reader.TryRead(out var frame))
            frame.Written?.TrySetCanceled();
    }
}
