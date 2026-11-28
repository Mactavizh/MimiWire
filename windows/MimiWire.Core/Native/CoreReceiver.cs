namespace MimiWire.Core.Native;

/// <summary>One producer calls Push and Process, and one real-time consumer calls Pull.</summary>
public sealed class CoreReceiver : IDisposable
{
    private readonly ReceiverHandle _handle;
    private readonly object _producerGate = new();
    private int _active = 1;
    private int _pulling;
    private bool _disposed;

    public CoreReceiver(MwReceiverConfig config)
    {
        _handle = CoreNative.ReceiverCreate(in config);
        if (_handle.IsInvalid)
        {
            _handle.Dispose();
            throw new ArgumentException("Native receiver rejected the configuration.", nameof(config));
        }
    }

    public unsafe MwStatus Push(in MwFrameHeader header, ReadOnlySpan<byte> payload, ulong arrivalUs)
    {
        lock (_producerGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            fixed (byte* bytes = payload)
                return CoreNative.ReceiverPush(_handle, in header, bytes, (uint)payload.Length, arrivalUs);
        }
    }

    public MwStatus Process(ulong nowUs)
    {
        lock (_producerGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CoreNative.ReceiverProcess(_handle, nowUs);
        }
    }

    public unsafe MwStatus Pull(Span<float> stereo, ulong renderClockSamples, ulong nowUs)
    {
        if (stereo.IsEmpty || (stereo.Length & 1) != 0)
            return MwStatus.InvalidArgument;

        Interlocked.Exchange(ref _pulling, 1);
        try
        {
            if (Volatile.Read(ref _active) == 0)
            {
                stereo.Clear();
                return MwStatus.Ok;
            }

            fixed (float* output = stereo)
                return CoreNative.ReceiverPull(_handle.DangerousGetHandle(), output, (uint)(stereo.Length / 2),
                    renderClockSamples, nowUs);
        }
        finally
        {
            Volatile.Write(ref _pulling, 0);
            GC.KeepAlive(this);
        }
    }

    public MwReceiverStats GetStats()
    {
        lock (_producerGate)
        {
            if (_disposed)
                return default;
            CoreNative.ReceiverGetStats(_handle, out var stats);
            return stats;
        }
    }

    public void Reset()
    {
        lock (_producerGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Quiesce();
            try { CoreNative.ReceiverReset(_handle); }
            finally { Volatile.Write(ref _active, 1); }
        }
    }

    public MwStatus UpdateConfig(MwReceiverConfig config)
    {
        lock (_producerGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Quiesce();
            try { return CoreNative.ReceiverUpdateConfig(_handle, in config); }
            finally { Volatile.Write(ref _active, 1); }
        }
    }

    private void Quiesce()
    {
        Interlocked.Exchange(ref _active, 0);
        var spin = new SpinWait();
        while (Volatile.Read(ref _pulling) != 0)
            spin.SpinOnce();
    }

    public void Dispose()
    {
        lock (_producerGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Quiesce();
            _handle.Dispose();
        }
    }
}
