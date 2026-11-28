using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using static AudioProbe.Wasapi;

namespace AudioProbe;

internal static unsafe class Program
{
    private const int Render = 0;
    private const int Capture = 1;
    private const int Multimedia = 1;

    private static int Main(string[] args)
    {
        string path = args.Length == 0 ? "s2_report.json" : args[0];
        var renderEndpoints = new List<Endpoint>();
        var captureEndpoints = new List<Endpoint>();
        var enumeration = new ProbeResult();
        var render = new ProbeResult();
        var loopback = new ProbeResult();
        int initialized = CoInitializeEx(0, 0); // MTA
        try
        {
            enumeration.Check("CoInitializeEx(MTA)", initialized);
            enumeration.Check("CoCreateInstance(MMDeviceEnumerator)", CreateEnumerator(out nint enumerator));
            using var enumeratorOwner = new ComOwner(enumerator);
            Attempt(enumeration, () =>
            {
                Enumerate(enumerator, Render, renderEndpoints, enumeration);
                Enumerate(enumerator, Capture, captureEndpoints, enumeration);
            });
            Attempt(render, () => RunRender(enumerator, render));
        }
        catch (COMException error) { enumeration.Fail(error); }
        finally
        {
            if (initialized >= 0)
            {
                try { Attempt(loopback, () => RunLoopback(loopback)); }
                finally { CoUninitialize(); }
            }
        }

        bool passed = enumeration.Passed && render.Passed && loopback.Passed;
        var report = new
        {
            passed, osVersion = Environment.OSVersion.Version.ToString(),
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), pid = Environment.ProcessId,
            defaultEndpointRole = "Multimedia", renderEndpoints, captureEndpoints, enumeration, render, loopback
        };
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        foreach (Endpoint endpoint in renderEndpoints.Concat(captureEndpoints))
            Console.WriteLine($"{endpoint.Flow}: {endpoint.FriendlyName}{(endpoint.Default ? " [default]" : "")}"
                + $" · {endpoint.MixFormat.SampleRate} Hz / {endpoint.MixFormat.Channels} ch / {endpoint.MixFormat.Bits} bit");
        Print("Enumeration", enumeration);
        Print("IAudioClient3", render);
        Print("Process exclusion", loopback);
        Console.WriteLine(Path.GetFullPath(path));
        return passed ? 0 : 1;
    }

    private static void Attempt(ProbeResult result, Action run)
    {
        try { run(); result.Passed = true; }
        catch (COMException error) { result.Fail(error); }
        catch (Exception error) { result.Error = error.Message; }
    }

    private static void Print(string label, ProbeResult result) => Console.WriteLine(result.Passed
        ? $"{label}: OK {JsonSerializer.Serialize(result.Summary)}"
        : $"{label}: {result.Error ?? "skipped"}");

    private static void Enumerate(nint enumerator, int flow, List<Endpoint> endpoints, ProbeResult result)
    {
        string label = flow == Render ? "Render" : "Capture";
        nint defaultDevice = 0;
        int defaultHr = GetDefaultEndpoint(enumerator, flow, Multimedia, &defaultDevice);
        result.Record($"{label}.GetDefaultAudioEndpoint", defaultHr);
        using var defaultOwner = new ComOwner(defaultDevice);
        string? defaultId = defaultHr >= 0 ? EndpointId(defaultDevice) : null;
        nint collection = 0;
        result.Check($"{label}.EnumAudioEndpoints", EnumEndpoints(enumerator, flow, &collection));
        using var collectionOwner = new ComOwner(collection);
        uint count = 0;
        Check("IMMDeviceCollection.GetCount", Count(collection, &count));

        for (uint index = 0; index < count; index++)
        {
            nint device = 0;
            Check("IMMDeviceCollection.Item", Item(collection, index, &device));
            using var deviceOwner = new ComOwner(device);
            string id = EndpointId(device);
            string name = FriendlyName(device);
            nint audio = 0;
            Check("IMMDevice.Activate(IAudioClient)", Activate(device, Client, &audio));
            using var audioOwner = new ComOwner(audio);
            WaveFormat* format = null;
            Check("IAudioClient.GetMixFormat", GetMixFormat(audio, &format));
            try { endpoints.Add(new Endpoint(label, id, name, id == defaultId, Describe(format))); }
            finally { Marshal.FreeCoTaskMem((nint)format); }
        }
        result.Summary[$"active{label}"] = count;
    }

    private static void RunRender(nint enumerator, ProbeResult result)
    {
        nint device = 0;
        result.Check("GetDefaultAudioEndpoint", GetDefaultEndpoint(enumerator, Render, Multimedia, &device));
        using var deviceOwner = new ComOwner(device);
        result.Details["endpointId"] = EndpointId(device);
        nint audio = 0;
        result.Check("Activate(IAudioClient3)", Activate(device, Client3, &audio));
        using var audioOwner = new ComOwner(audio);
        WaveFormat* format = null;
        result.Check("GetMixFormat", GetMixFormat(audio, &format));
        try { PumpRender(audio, format, result); }
        finally { Marshal.FreeCoTaskMem((nint)format); }
    }

    private static void PumpRender(nint audio, WaveFormat* format, ProbeResult result)
    {
        result.Details["format"] = Describe(format);
        EnginePeriod period = default;
        result.Check("GetSharedModeEnginePeriod", GetEnginePeriod(audio, format, &period));
        double msPerFrame = 1000.0 / format->SampleRate;
        result.Details["periods"] = new
        {
            @default = new { frames = period.Default, ms = period.Default * msPerFrame },
            fundamental = new { frames = period.Fundamental, ms = period.Fundamental * msPerFrame },
            min = new { frames = period.Min, ms = period.Min * msPerFrame },
            max = new { frames = period.Max, ms = period.Max * msPerFrame }
        };
        result.Summary["minPeriodMs"] = period.Min * msPerFrame;
        using var ready = new AutoResetEvent(false);
        result.Check("InitializeSharedAudioStream(minimum)", InitializeSharedAudioStream(audio, EventCallback, period.Min, format));
        result.Check("SetEventHandle", SetEventHandle(audio, ready.SafeWaitHandle.DangerousGetHandle()));
        uint bufferFrames = 0;
        result.Check("GetBufferSize", GetBufferSize(audio, &bufferFrames));
        result.Details["bufferFrames"] = bufferFrames;
        nint render = 0, clock = 0;
        result.Check("GetService(IAudioRenderClient)", GetService(audio, RenderClient, &render));
        using var renderOwner = new ComOwner(render);
        result.Check("GetService(IAudioClock)", GetService(audio, Clock, &clock));
        using var clockOwner = new ComOwner(clock);
        ulong frequency = 0;
        result.Check("IAudioClock.GetFrequency", ClockFrequency(clock, &frequency));
        result.Details["clockFrequencyHz"] = frequency;
        result.Check("Prime.GetBuffer", RenderSilence(render, bufferFrames, out int releaseHr));
        result.Check("Prime.ReleaseBuffer(SILENT)", releaseHr);
        var watch = Stopwatch.StartNew();
        result.Check("Start", Start(audio));
        long start = Stopwatch.GetTimestamp();
        ClockSample first = default, last = default;
        uint written = bufferFrames, pumps = 0;
        try
        {
            result.Check("IAudioClock.GetPosition(first)", ClockPosition(clock, &first));
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 300)
            {
                if (!ready.WaitOne(5))
                    continue;
                uint padding = 0;
                Check("GetCurrentPadding", GetPadding(audio, &padding));
                uint available = bufferFrames - padding;
                if (available != 0)
                {
                    Check("IAudioRenderClient.GetBuffer", RenderSilence(render, available, out releaseHr));
                    Check("IAudioRenderClient.ReleaseBuffer(SILENT)", releaseHr);
                    written += available;
                    pumps++;
                }
            }
            result.Check("IAudioClock.GetPosition(last)", ClockPosition(clock, &last));
            result.Details["elapsedMs"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        finally { result.Record("Stop", Stop(audio)); }

        result.Details["clock"] = new
        {
            first = new { first.Position, first.Qpc100ns }, last = new { last.Position, last.Qpc100ns },
            qpcDeltaMs = ((double)last.Qpc100ns - first.Qpc100ns) / 10000,
            positionDeltaMs = ((double)last.Position - first.Position) * 1000 / frequency,
            managedQpcFrequency = Stopwatch.Frequency, totalMs = watch.Elapsed.TotalMilliseconds
        };
        result.Summary["silentFramesSubmitted"] = written;
        result.Summary["renderPumps"] = pumps;
        Check("Stop", result.LastHr);
        if (pumps == 0 || last.Position <= first.Position || last.Qpc100ns <= first.Qpc100ns)
            throw new InvalidOperationException("No render progress or audio-clock advancement was observed.");
    }

    private static void RunLoopback(ProbeResult result)
    {
        var handler = new ActivationHandler();
        nint callback = Marshal.GetComInterfaceForObject<ActivationHandler, IActivateAudioInterfaceCompletionHandler>(handler);
        using var callbackOwner = new ComOwner(callback);
        Guid agile = Agile;
        result.Check("CompletionHandler.QueryInterface(IAgileObject)", Marshal.QueryInterface(callback, in agile, out nint marker));
        using var markerOwner = new ComOwner(marker);
        uint pid = (uint)Environment.ProcessId;
        result.Details["excludedProcessId"] = pid;
        result.Details["activationMode"] = "PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE";
        result.Check("ActivateAudioInterfaceAsync", ActivateExclusionLoopback(pid, callback, out nint operation));
        using var operationOwner = new ComOwner(operation);
        if (!handler.Completed.Task.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("ActivateAudioInterfaceAsync completion exceeded 10 seconds.");
        var (getResult, activation, audio) = GetActivateResult(operation);
        using var audioOwner = new ComOwner(audio);
        result.Check("GetActivateResult", getResult);
        result.Check("ActivationResult", activation);

        WaveFormat format = WaveFormat.StereoFloat48k;
        result.Details["format"] = Describe(&format);
        result.Details["streamFlags"] = $"0x{LoopbackFlags:X8}";
        result.Check("Initialize", Initialize(audio, LoopbackFlags, &format));
        nint capture = 0;
        result.Check("GetService(IAudioCaptureClient)", GetService(audio, CaptureClient, &capture));
        using var captureOwner = new ComOwner(capture);
        result.Check("Start", Start(audio));
        var packets = new PacketStats();
        long start = Stopwatch.GetTimestamp();
        int iterations = 0, measured = 0;
        long before = 0, allocated = -1;
        try
        {
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 500)
            {
                // Warm up the pump and waits before measuring 100 consecutive calls.
                if (iterations == 10)
                    before = GC.GetAllocatedBytesForCurrentThread();
                DrainPackets(capture, ref packets);
                Thread.Sleep(1);
                if (++iterations is > 10 and <= 110)
                    measured++;
                if (iterations == 110)
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (packets.NextHr < 0 || packets.GetHr < 0 || packets.ReleaseHr < 0)
                    break;
            }
        }
        finally { result.Record("Stop", Stop(audio)); }

        int stop = result.LastHr;
        result.Details["elapsedMs"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        result.Summary["packets"] = packets.Packets;
        result.Details["capturedFrames"] = packets.Frames;
        result.Details["silentFlagPackets"] = packets.SilentPackets;
        result.Details["discontinuityFlagPackets"] = packets.DiscontinuityPackets;
        result.Details["pumpIterations"] = iterations;
        result.Summary["allocationIterations"] = measured;
        result.Summary["allocatedBytes"] = allocated >= 0 ? allocated : null;
        result.Check("GetNextPacketSize", packets.NextHr);
        if (packets.Packets > 0 || packets.GetHr < 0 || packets.ReleaseHr < 0)
        {
            result.Check("GetBuffer", packets.GetHr);
            result.Check("ReleaseBuffer", packets.ReleaseHr);
        }
        Check("Stop", stop);
        if (packets.Packets == 0 || measured != 100 || allocated != 0)
            throw new InvalidOperationException("Expected at least one packet and 100 pump iterations with zero managed allocation.");
    }

    private static void DrainPackets(nint capture, ref PacketStats stats)
    {
        uint pending = 0;
        while ((stats.NextHr = NextPacket(capture, &pending)) >= 0 && pending != 0)
        {
            uint frames = 0, flags = 0;
            stats.GetHr = CaptureBuffer(capture, &frames, &flags);
            if (stats.GetHr != 0) // Includes AUDCLNT_S_BUFFER_EMPTY, which has no acquired buffer.
                break;
            stats.ReleaseHr = ReleaseCaptureBuffer(capture, frames);
            if (stats.ReleaseHr < 0)
                break;
            stats.Packets++;
            stats.Frames += frames;
            if ((flags & Silent) != 0)
                stats.SilentPackets++;
            if ((flags & 1) != 0)
                stats.DiscontinuityPackets++;
        }
    }

    private static MixFormat Describe(WaveFormat* format)
    {
        int tag = format->Tag;
        if (tag == 0xfffe && format->ExtraSize >= 22)
            tag = *(int*)((byte*)format + 24); // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT or PCM in WAVEFORMATEXTENSIBLE.
        return new MixFormat(format->SampleRate, format->Channels, format->Bits, tag switch
        {
            1 => "PCM", 3 => "IEEE_FLOAT", _ => $"0x{tag:X4}"
        });
    }

    private sealed record Endpoint(string Flow, string Id, string FriendlyName, bool Default, MixFormat MixFormat);
    private sealed record MixFormat(uint SampleRate, ushort Channels, ushort Bits, string Encoding);

    private struct PacketStats
    {
        internal int NextHr, GetHr, ReleaseHr;
        internal uint Packets, Frames, SilentPackets, DiscontinuityPackets;
    }

    private sealed class ProbeResult
    {
        public bool Passed { get; set; }
        public string? Error { get; set; }
        public Dictionary<string, string> HResults { get; } = new();
        public Dictionary<string, object?> Summary { get; } = new();
        public Dictionary<string, object> Details { get; } = new();
        internal int LastHr { get; private set; }

        internal void Record(string call, int hr)
        {
            HResults[call] = Hex(hr);
            LastHr = hr;
        }

        internal void Check(string call, int hr)
        {
            Record(call, hr);
            Wasapi.Check(call, hr);
        }

        internal void Fail(COMException error) => Error = error.Message;
    }
}
