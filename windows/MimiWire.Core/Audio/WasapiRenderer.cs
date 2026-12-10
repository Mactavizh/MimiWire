using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using MimiWire.Core.Config;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;
using static MimiWire.Core.Audio.WasapiInterop;

namespace MimiWire.Core.Audio;

public enum OutputEndpointState { Ready, FollowingDefault, EndpointMissing }

public sealed record RenderEndpoint(string EndpointId, string FriendlyName, bool IsDefault,
    uint MixSampleRate, ushort MixChannels)
{
    internal string? AdapterName { get; init; }
}

public sealed record VirtualMicCable(RenderEndpoint RenderEndpoint, string? PairedCaptureHint, bool IsKnownVirtualCable);

internal sealed record EndpointStatus(OutputEndpointState State, RenderEndpoint? Endpoint, string? Detail = null,
    S1EndpointLost? S1Loss = null, VirtualMicEndpointState VirtualMicState = VirtualMicEndpointState.NotSelected);

[GeneratedComClass]
internal sealed unsafe partial class EndpointNotification(AutoResetEvent changed) : IMMNotificationClient
{
    private readonly object _gate = new();
    private bool _active = true;

    private int Signal()
    {
        lock (_gate)
        {
            if (_active)
                changed.Set();
        }
        return 0;
    }

    internal void Stop()
    {
        lock (_gate)
            _active = false;
    }

    public int OnDeviceStateChanged(char* id, uint state) => Signal();
    public int OnDeviceAdded(char* id) => Signal();
    public int OnDeviceRemoved(char* id) => Signal();
    public int OnDefaultDeviceChanged(int flow, int role, char* id) => flow == Render && role == Multimedia ? Signal() : 0;
    public int OnPropertyValueChanged(char* id, PropertyKey key) => Signal();
}

public sealed unsafe class WasapiRenderer : IDisposable
{
    private readonly AudioOutputPump _pump;
    private readonly Action<EndpointStatus> _status;
    private readonly bool _allowDefault;
    private readonly bool _requireVirtualCable;
    private readonly AutoResetEvent _changes = new(false);
    private readonly AutoResetEvent _audio = new(false);
    private readonly object _settings = new();
    private readonly Thread _thread;
    private string? _endpointId;
    private TaskCompletionSource? _selection;
    private Exception? _terminalError;
    private int _stopping;
    private ExplicitOutputDisconnectBehavior _disconnectBehavior;

    internal WasapiRenderer(AudioOutputPump pump, Action<EndpointStatus> status, bool allowDefault = true,
        bool requireVirtualCable = false, ExplicitOutputDisconnectBehavior disconnectBehavior = ExplicitOutputDisconnectBehavior.Stop)
    {
        _pump = pump;
        _status = status;
        _allowDefault = allowDefault;
        _requireVirtualCable = requireVirtualCable;
        _disconnectBehavior = disconnectBehavior;
        _thread = new Thread(Run) { IsBackground = true, Name = "MimiWire WASAPI render" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public static Task<IReadOnlyList<RenderEndpoint>> EnumerateEndpointsAsync(CancellationToken ct = default) =>
        Task.Run(Enumerate, ct);

    public static Task<IReadOnlyList<VirtualMicCable>> DetectVirtualMicEndpointsAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<VirtualMicCable>>(() =>
        {
            var endpoints = Enumerate();
            ct.ThrowIfCancellationRequested();
            var inputs = EnumerateCaptureNames();
            return Array.AsReadOnly(endpoints.Select(endpoint =>
            {
                ct.ThrowIfCancellationRequested();
                string name = endpoint.FriendlyName;
                string? family = VirtualCableFamily(endpoint.AdapterName);
                string? hint = family is null ? null : MatchCapture(name, family, inputs);
                return new VirtualMicCable(endpoint, hint, family is not null);
            }).ToArray());
        }, ct);

    private static readonly string[] VirtualCableNames =
        ["VB-Audio", "Virtual Audio Cable", "VoiceMeeter", "NetEase Virtual", "Hi-Fi Cable"];

    internal static string? VirtualCableFamily(string? adapterName) =>
        VirtualCableNames.FirstOrDefault(pattern => adapterName?.Contains(pattern, StringComparison.OrdinalIgnoreCase) == true);

    private static string? MatchCapture(string renderName, string family, List<string> captures)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        string expected = renderName.Replace("Input", "Output", comparison)
            .Replace("In ", "Out ", comparison);
        string? exact = captures.Find(name => name.Equals(expected, comparison));
        if (exact is not null)
            return exact;
        int first = renderName.IndexOf('(');
        string qualifier = first >= 0 ? renderName[first..] : family.Replace("Input", "Output", comparison);
        var matching = captures.Where(name => name.Contains(qualifier, comparison)).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }

    private static List<string> EnumerateCaptureNames()
    {
        Check(CoInitializeEx(0, 0));
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CreateEnumerator();
            Check(enumerator.EnumAudioEndpoints(Capture, Active, out nint devices));
            collection = Wrap<IMMDeviceCollection>(devices);
            Check(collection.GetCount(out uint count));
            var names = new List<string>();
            for (uint index = 0; index < count; index++)
            {
                Check(collection.Item(index, out nint pointer));
                var device = Wrap<IMMDevice>(pointer);
                try { names.Add(FriendlyName(device, EndpointId(device))); }
                catch (COMException ex) when (ex.HResult is NotFound or DeviceInvalidated) { }
                finally { Release(device); }
            }
            return names;
        }
        finally
        {
            Release(collection);
            Release(enumerator);
            CoUninitialize();
        }
    }

    internal Task SelectAsync(string? endpointId)
    {
        lock (_settings)
        {
            ObjectDisposedException.ThrowIf(_stopping != 0, this);
            if (_terminalError is not null)
                return Task.FromException(_terminalError);
            _selection?.TrySetCanceled();
            _selection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _endpointId = endpointId is "default" ? null : endpointId;
            _changes.Set();
            return _selection.Task;
        }
    }

    internal void SetDisconnectBehavior(ExplicitOutputDisconnectBehavior behavior)
    {
        lock (_settings)
        {
            if (_stopping == 0 && _disconnectBehavior != behavior)
            {
                _disconnectBehavior = behavior;
                _changes.Set();
            }
        }
    }

    private static IReadOnlyList<RenderEndpoint> Enumerate()
    {
        Check(CoInitializeEx(0, 0));
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CreateEnumerator();
            string? defaultId = DefaultId(enumerator);
            Check(enumerator.EnumAudioEndpoints(Render, Active, out nint devices));
            collection = Wrap<IMMDeviceCollection>(devices);
            Check(collection.GetCount(out uint count));
            var result = new List<RenderEndpoint>();
            for (uint i = 0; i < count; i++)
            {
                Check(collection.Item(i, out nint pointer));
                var device = Wrap<IMMDevice>(pointer);
                try
                {
                    Guid iid = typeof(IAudioClient).GUID;
                    Check(device.Activate(in iid, InProc, 0, out nint audioClient));
                    var client = Wrap<IAudioClient>(audioClient);
                    try { result.Add(Describe(device, client, defaultId)); }
                    finally { Release(client); }
                }
                catch (COMException ex) when (ex.HResult is NotFound or DeviceInvalidated) { }
                finally { Release(device); }
            }
            return result.AsReadOnly();
        }
        finally
        {
            Release(collection);
            Release(enumerator);
            CoUninitialize();
        }
    }

    private void Run()
    {
        IMMDeviceEnumerator? enumerator = null;
        var notification = new EndpointNotification(_changes);
        nint unknown = 0;
        nint notify = 0;
        bool registered = false;
        bool initialized = false;
        RenderStream? stream = null;
        TaskCompletionSource? routeSelection = null;
        var route = new S1OutputRoute(null);
        try
        {
            Check(CoInitializeEx(0, 0));
            initialized = true;
            enumerator = CreateEnumerator();
            unknown = Wrappers.GetOrCreateComInterfaceForObject(notification, CreateComInterfaceFlags.None);
            Guid iid = typeof(IMMNotificationClient).GUID;
            Check(Marshal.QueryInterface(unknown, in iid, out notify));
            Check(enumerator.RegisterEndpointNotificationCallback(notify));
            registered = true;
            nint* handles = stackalloc nint[2]
            {
                _changes.SafeWaitHandle.DangerousGetHandle(), _audio.SafeWaitHandle.DangerousGetHandle()
            };
            while (Volatile.Read(ref _stopping) == 0)
            {
                string? selected;
                TaskCompletionSource? selection;
                ExplicitOutputDisconnectBehavior behavior;
                lock (_settings)
                {
                    selected = _endpointId;
                    selection = _selection;
                    behavior = _disconnectBehavior;
                }
                if (selection != routeSelection)
                {
                    routeSelection = selection;
                    route = new S1OutputRoute(selected);
                }
                route.ApplyDisconnectBehavior(behavior);

                try
                {
                    if (_allowDefault)
                    {
                        string? defaultId = DefaultId(enumerator);
                        PublishSelection(route.Resolve(defaultId, behavior, id =>
                        {
                            SelectDevice(id, defaultId);
                            return stream?.Endpoint;
                        }), selection);
                    }
                    else
                    {
                        var virtualState = SelectDevice(selected, null);
                        var state = stream is null ? OutputEndpointState.EndpointMissing : OutputEndpointState.Ready;
                        PublishSelection(new EndpointStatus(state, stream?.Endpoint,
                            stream is null ? "Selected audio output is unavailable." : null, VirtualMicState: virtualState), selection);
                    }

                    VirtualMicEndpointState SelectDevice(string? id, string? currentDefault)
                    {
                        using var device = OpenDevice(enumerator, id);
                        bool recognized = device.Value is not null &&
                            (!_requireVirtualCable || device.Value is IMMEndpoint endpoint &&
                                endpoint.GetDataFlow(out int flow) >= 0 && flow == Render &&
                                VirtualCableFamily(TryGetAdapterName(device.Value)) is not null);
                        if (!recognized || !string.Equals(id, stream?.Endpoint.EndpointId, StringComparison.OrdinalIgnoreCase))
                        {
                            stream?.Dispose();
                            stream = null;
                            _pump.ClearPeaks();
                            if (recognized)
                            {
                                try { stream = new RenderStream(device.Value!, currentDefault, handles[1]); }
                                catch (COMException ex) when (ex.HResult is NotFound or DeviceInvalidated)
                                { return VirtualMicEndpointState.Disconnected; }
                            }
                        }
                        return id is null ? VirtualMicEndpointState.NotSelected :
                            device.Value is null ? VirtualMicEndpointState.Disconnected :
                            recognized ? VirtualMicEndpointState.Ready : VirtualMicEndpointState.Unrecognized;
                    }
                }
                catch (COMException ex)
                {
                    stream?.Dispose();
                    stream = null;
                    _pump.ClearPeaks();
                    if (_allowDefault && !route.FollowsDefault)
                        route.ExplicitUnavailable(ExplicitOutputDisconnectBehavior.Stop);
                    var status = _allowDefault ? route.Report(null, ex.Message) :
                        new EndpointStatus(OutputEndpointState.EndpointMissing, null, ex.Message,
                            VirtualMicState: selected is null ? VirtualMicEndpointState.NotSelected : VirtualMicEndpointState.Disconnected);
                    PublishSelection(status, selection);
                }

                while (Volatile.Read(ref _stopping) == 0)
                {
                    uint signaled = WaitForMultipleObjects(stream is null ? 1u : 2u, handles, 0,
                        stream is null ? uint.MaxValue : 2000u);
                    if (signaled != 1 || !stream!.Render(_pump))
                    {
                        if (signaled != 0 && stream is not null)
                        {
                            stream.Dispose();
                            stream = null;
                            _pump.ClearPeaks();
                        }
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_settings)
            {
                _terminalError = ex;
                _selection?.TrySetException(ex);
            }
            _status(new EndpointStatus(OutputEndpointState.EndpointMissing, null, ex.Message));
        }
        finally
        {
            stream?.Dispose();
            notification.Stop();
            if (registered)
                enumerator!.UnregisterEndpointNotificationCallback(notify);
            if (notify != 0) Marshal.Release(notify);
            if (unknown != 0) Marshal.Release(unknown);
            Release(enumerator);
            if (initialized) CoUninitialize();
            _pump.ClearPeaks();
        }

        void PublishSelection(EndpointStatus status, TaskCompletionSource? selection)
        {
            lock (_settings)
            {
                if (_selection != selection || _stopping != 0)
                    return;
                _status(status);
                selection?.TrySetResult();
            }
        }
    }

    private readonly struct DeviceOwner(IMMDevice? value) : IDisposable
    {
        internal IMMDevice? Value => value;
        public void Dispose() => Release(value);
    }

    private static DeviceOwner OpenDevice(IMMDeviceEnumerator enumerator, string? id)
    {
        if (id is null)
            return default;
        fixed (char* name = id)
        {
            int hr = enumerator.GetDevice(name, out nint pointer);
            if (hr == NotFound)
                return default;
            Check(hr);
            var device = Wrap<IMMDevice>(pointer);
            try
            {
                Check(device.GetState(out uint state));
                if ((state & Active) != 0)
                    return new DeviceOwner(device);
            }
            catch
            {
                Release(device);
                throw;
            }
            Release(device);
            return default;
        }
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator)
    {
        int hr = enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out nint pointer);
        if (hr == NotFound)
            return null;
        Check(hr);
        var device = Wrap<IMMDevice>(pointer);
        try { return EndpointId(device); }
        finally { Release(device); }
    }

    private static RenderEndpoint Describe(IMMDevice device, IAudioClient client, string? defaultId)
    {
        string id = EndpointId(device);
        string name = FriendlyName(device, id);
        Check(client.GetMixFormat(out WaveFormat* mix));
        try
        {
            return new RenderEndpoint(id, name, string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
                mix->SamplesPerSec, mix->Channels) { AdapterName = TryGetAdapterName(device) };
        }
        finally { Marshal.FreeCoTaskMem((nint)mix); }
    }

    private static string? TryGetAdapterName(IMMDevice device)
    {
        try { return AdapterName(device); }
        catch (COMException) { return null; }
    }

    private sealed class RenderStream : IDisposable
    {
        private const uint Flags = 0x00040000 | 0x80000000 | 0x08000000;
        private const uint Silent = 2;
        private IAudioClient? _client;
        private IAudioRenderClient? _render;
        private IAudioClock? _clock;
        private readonly uint _capacity;
        private readonly ulong _frequency;
        private ulong _clockSamples, _clockUs;
        private readonly nint _mmcss;
        internal RenderEndpoint Endpoint { get; }

        internal RenderStream(IMMDevice device, string? defaultId, nint signal)
        {
            var format = WaveFormat.StereoFloat;
            try
            {
                Guid iid = typeof(IAudioClient3).GUID;
                if (device.Activate(in iid, InProc, 0, out nint instance) >= 0)
                {
                    var lowLatency = Wrap<IAudioClient3>(instance);
                    _client = lowLatency;
                    if (lowLatency.GetSharedModeEnginePeriod(&format, out _, out _, out uint min, out _) < 0 ||
                        lowLatency.InitializeSharedAudioStream(Flags, min, &format, 0) < 0)
                    {
                        Release(_client);
                        _client = null;
                    }
                }
                if (_client is null)
                {
                    iid = typeof(IAudioClient).GUID;
                    Check(device.Activate(in iid, InProc, 0, out instance));
                    _client = Wrap<IAudioClient>(instance);
                    Check(_client.Initialize(0, Flags, 0, 0, &format, 0));
                }
                Endpoint = Describe(device, _client, defaultId);
                Check(_client.GetBufferSize(out _capacity));
                Check(_client.SetEventHandle(signal));
                iid = typeof(IAudioRenderClient).GUID;
                Check(_client.GetService(in iid, out instance));
                _render = Wrap<IAudioRenderClient>(instance);
                iid = typeof(IAudioClock).GUID;
                Check(_client.GetService(in iid, out instance));
                _clock = Wrap<IAudioClock>(instance);
                Check(_clock.GetFrequency(out _frequency));
                Check(_render.GetBuffer(_capacity, out _));
                Check(_render.ReleaseBuffer(_capacity, Silent));
                _mmcss = AvSetMmThreadCharacteristics("Pro Audio", out _);
                Check(_client.Start());
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool Render(AudioOutputPump pump)
        {
            if (_client!.GetCurrentPadding(out uint padding) < 0 || padding > _capacity)
                return false;
            uint frames = _capacity - padding;
            if (frames == 0)
                return true;
            if (_render!.GetBuffer(frames, out float* samples) < 0)
                return false;
            if (_clock!.GetPosition(out ulong position, out ulong qpc100ns) >= 0)
            {
                _clockSamples = (ulong)((UInt128)position * 48000 / _frequency);
                _clockUs = qpc100ns / 10;
            }
            pump.Fill(new Span<float>(samples, checked((int)frames * 2)), _clockSamples,
                _clockUs == 0 ? MonotonicClock.NowUs : _clockUs);
            return _render.ReleaseBuffer(frames, 0) >= 0;
        }

        public void Dispose()
        {
            if (_mmcss != 0)
                AvRevertMmThreadCharacteristics(_mmcss);
            _client?.Stop();
            Release(_clock);
            Release(_render);
            Release(_client);
        }
    }

    public void Dispose()
    {
        lock (_settings)
        {
            if (Interlocked.Exchange(ref _stopping, 1) != 0)
                return;
            _selection?.TrySetCanceled();
            _changes.Set();
        }
        _thread.Join();
        _audio.Dispose();
        _changes.Dispose();
    }
}
