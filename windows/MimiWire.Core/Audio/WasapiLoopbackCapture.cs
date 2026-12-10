using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32.SafeHandles;
using MimiWire.Core.Transport;
using static MimiWire.Core.Audio.WasapiInterop;

namespace MimiWire.Core.Audio;

[GeneratedComClass]
internal sealed partial class LoopbackActivation : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    internal readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int ActivateCompleted(nint operation)
    {
        Completed.TrySetResult();
        return 0;
    }
}

internal abstract unsafe partial class WasapiCapture(bool syntheticTone, ulong mediaDeadlineUs) : IDisposable
{
    protected const uint ConvertFlags = 0x80000000 | 0x08000000;
    private const uint Silent = 2;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly float[] _ring = new float[48 * 120 * 2];
    private long _written, _read;
    private ulong _nextFrameUs, _startUs;
    private int _stopped;
    private double _tonePhase;
    private float _peakL, _peakR, _rmsL, _rmsR;

    internal Task Started => _started.Task;
    internal Task Completion => _finished.Task;
    internal float PeakL => Volatile.Read(ref _peakL);
    internal float PeakR => Volatile.Read(ref _peakR);
    internal float RmsL => Volatile.Read(ref _rmsL);
    internal float RmsR => Volatile.Read(ref _rmsR);
    internal float WaveformRms => MimiWire.Core.Session.AudioWaveformSample.Stereo(RmsL, RmsR);

    protected CancellationToken StopToken => _stop.Token;
    protected abstract IAudioClient Activate();

    protected void StartCapture(string name, uint flags, bool eventDriven)
    {
        if (syntheticTone)
        {
            _started.TrySetResult();
            _finished.TrySetResult();
            return;
        }
        var thread = new Thread(() => Run(flags, eventDriven)) { IsBackground = true, Name = name };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    // Runs on the encoder worker. WASAPI may supply no samples for arbitrarily long stretches.
    internal bool TryReadFrame(Span<float> stereo, int frameMs, ulong nowUs, out ulong timestamp,
        out ulong deadline, out bool isSilent)
    {
        timestamp = deadline = 0;
        isSilent = true;
        ulong periodUs = (ulong)frameMs * 1000;
        if (_nextFrameUs == 0)
        {
            _startUs = nowUs;
            _nextFrameUs = nowUs + periodUs;
        }
        if (nowUs < _nextFrameUs)
            return false;
        if (nowUs - _nextFrameUs > mediaDeadlineUs)
            _nextFrameUs += (nowUs - _nextFrameUs) / periodUs * periodUs;
        timestamp = (_nextFrameUs - _startUs) * 48 / 1000;
        deadline = _nextFrameUs + mediaDeadlineUs;
        _nextFrameUs += periodUs;

        if (syntheticTone)
        {
            for (int i = 0; i < stereo.Length; i += 2)
            {
                stereo[i] = stereo[i + 1] = .35f * (float)Math.Sin(_tonePhase);
                _tonePhase += 2 * Math.PI * 440 / 48000;
                if (_tonePhase >= 2 * Math.PI)
                    _tonePhase -= 2 * Math.PI;
            }
        }
        else
        {
            long end = Volatile.Read(ref _written);
            long oldestAllowed = end - (48 * 30 * 2);
            long first = Math.Max(_read, oldestAllowed);
            int count = (int)Math.Min(end - first, stereo.Length);
            for (int i = 0; i < count; i++)
            {
                float sample = _ring[(int)((first + i) % _ring.Length)];
                stereo[i] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            }
            stereo[count..].Clear();
            Volatile.Write(ref _read, first + count);
        }

        float left = 0, right = 0;
        double energyL = 0, energyR = 0;
        for (int i = 0; i < stereo.Length; i += 2)
        {
            left = Math.Max(left, Math.Abs(stereo[i]));
            right = Math.Max(right, Math.Abs(stereo[i + 1]));
            energyL += stereo[i] * stereo[i];
            energyR += stereo[i + 1] * stereo[i + 1];
        }
        isSilent = left == 0 && right == 0;
        Volatile.Write(ref _peakL, left);
        Volatile.Write(ref _peakR, right);
        Volatile.Write(ref _rmsL, (float)Math.Sqrt(2 * energyL / stereo.Length));
        Volatile.Write(ref _rmsR, (float)Math.Sqrt(2 * energyR / stereo.Length));
        return true;
    }

    private void Run(uint flags, bool eventDriven)
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        nint mmcss = 0;
        bool initialized = false;
        Exception? failure = null;
        try
        {
            Check(CoInitializeEx(0, 0));
            initialized = true;
            client = Activate();
            var format = WaveFormat.StereoFloat;
            Check(client.Initialize(0, flags, 0, 0, &format, 0));
            Guid iid = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(in iid, out nint service));
            capture = Wrap<IAudioCaptureClient>(service);
            using var packetReady = eventDriven ? new AutoResetEvent(false) : null;
            using var tick = eventDriven ? null : CreateCaptureTimer();
            SafeWaitHandle wake = packetReady?.SafeWaitHandle ?? tick!;
            if (eventDriven)
                Check(client.SetEventHandle(wake.DangerousGetHandle()));
            nint* handles = stackalloc nint[2]
            {
                _stop.Token.WaitHandle.SafeWaitHandle.DangerousGetHandle(), wake.DangerousGetHandle()
            };
            mmcss = AvSetMmThreadCharacteristics("Pro Audio", out _);
            Check(client.Start());
            _started.TrySetResult();
            try
            {
                uint wait;
                while ((wait = WaitForMultipleObjects(2, handles, 0, uint.MaxValue)) == 1)
                    Drain(capture);
                if (wait != 0)
                    throw new IOException("WASAPI capture wait failed.");
            }
            finally
            {
                client.Stop();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally
        {
            if (mmcss != 0) AvRevertMmThreadCharacteristics(mmcss);
            Release(capture);
            Release(client);
            if (initialized) CoUninitialize();
            if (failure is null)
            {
                _started.TrySetCanceled();
                _finished.TrySetResult();
            }
            else
            {
                _started.TrySetException(failure);
                _finished.TrySetException(failure);
            }
        }
    }

    private void Drain(IAudioCaptureClient capture)
    {
        while (!_stop.IsCancellationRequested)
        {
            Check(capture.GetNextPacketSize(out uint pending));
            if (pending == 0)
                return;
            int result = capture.GetBuffer(out float* samples, out uint frames, out uint flags, 0, 0);
            Check(result);
            if (result != 0)
                return;
            long start = _written;
            int count = (int)Math.Min((long)frames * 2, _ring.Length - (start - Volatile.Read(ref _read)));
            bool silent = (flags & Silent) != 0;
            for (int i = 0; i < count; i++)
                _ring[(int)((start + i) % _ring.Length)] = silent ? 0 : samples[i];
            Volatile.Write(ref _written, start + count);
            Check(capture.ReleaseBuffer(frames));
        }
    }

    private static SafeWaitHandle CreateCaptureTimer()
    {
        SafeWaitHandle tick = CreateWaitableTimerEx(0, null, 2, 0x001F0003);
        long due = -20_000;
        if (!tick.IsInvalid && SetWaitableTimer(tick, in due, 2, 0, 0, false))
            return tick;
        int error = Marshal.GetLastPInvokeError();
        tick.Dispose();
        throw new System.ComponentModel.Win32Exception(error);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial SafeWaitHandle CreateWaitableTimerEx(nint attributes, string? name, uint flags, uint access);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(SafeWaitHandle timer, in long due, int period, nint callback,
        nint argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        _stop.Cancel();
        _ = _finished.Task.ContinueWith(static (task, state) =>
        {
            _ = task.Exception;
            ((CancellationTokenSource)state!).Dispose();
        }, _stop, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

internal sealed unsafe partial class WasapiLoopbackCapture : WasapiCapture
{
    internal WasapiLoopbackCapture(bool syntheticTone, ulong mediaDeadlineUs) : base(syntheticTone, mediaDeadlineUs) =>
        StartCapture("MimiWire WASAPI loopback", 0x00020000 | ConvertFlags, eventDriven: false);

    protected override IAudioClient Activate()
    {
        var handler = new LoopbackActivation();
        nint unknown = Wrappers.GetOrCreateComInterfaceForObject(handler, CreateComInterfaceFlags.None);
        try
        {
            Guid callbackId = typeof(IActivateAudioInterfaceCompletionHandler).GUID;
            Check(Marshal.QueryInterface(unknown, in callbackId, out nint callback));
            try
            {
                Guid agileId = typeof(IAgileObject).GUID;
                Check(Marshal.QueryInterface(callback, in agileId, out nint agile));
                Marshal.Release(agile);
                var activation = new ActivationParameters(1, (uint)Environment.ProcessId, 1);
                var parameters = new PropVariant
                {
                    Type = 65, BlobSize = sizeof(ActivationParameters), BlobData = (nint)(&activation)
                };
                Guid audioId = typeof(IAudioClient).GUID;
                Check(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", in audioId, in parameters, callback,
                    out nint operation));
                try
                {
                    handler.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10), StopToken).GetAwaiter().GetResult();
                    var completed = Wrap<IActivateAudioInterfaceAsyncOperation>(operation);
                    operation = 0;
                    try
                    {
                        Check(completed.GetActivateResult(out int result, out nint client));
                        Check(result);
                        return Wrap<IAudioClient>(client);
                    }
                    finally { Release(completed); }
                }
                finally { if (operation != 0) Marshal.Release(operation); }
            }
            finally { Marshal.Release(callback); }
        }
        finally { Marshal.Release(unknown); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ActivationParameters(int Type, uint ProcessId, int Mode);

    [LibraryImport("mmdevapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ActivateAudioInterfaceAsync(string path, in Guid iid, in PropVariant parameters,
        nint callback, out nint operation);

}
