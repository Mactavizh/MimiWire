using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using static MimiWire.Core.Audio.WasapiInterop;

namespace MimiWire.Core.Audio;

[GeneratedComClass]
internal sealed unsafe partial class DefaultRenderNotification(Action defaultChanged, Action endpointsChanged) : IMMNotificationClient
{
    public int OnDeviceStateChanged(char* id, uint state)
    {
        if (state == Active)
            endpointsChanged();
        return 0;
    }

    public int OnDeviceAdded(char* id)
    {
        endpointsChanged();
        return 0;
    }

    public int OnDeviceRemoved(char* id) => 0;
    public int OnPropertyValueChanged(char* id, PropertyKey key) => 0;

    public int OnDefaultDeviceChanged(int flow, int role, char* id)
    {
        if (flow == Render && role == Multimedia)
            defaultChanged();
        return 0;
    }
}

internal sealed unsafe class WasapiEndpointMuteBackend : IEndpointMuteBackend
{
    private readonly object _gate = new();
    private readonly BlockingCollection<Action<IMMDeviceEnumerator?, bool>> _requests = new();
    private readonly Thread _thread;
    private bool _disposed;
    private volatile bool _ready;

    internal WasapiEndpointMuteBackend()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "MimiWire WASAPI endpoint mute" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public bool IsReady => Invoke((_, ready) => ready);

    public event Action? DefaultRenderEndpointChanged;
    public event Action? EndpointsChanged;

    public string? GetDefaultMultimediaRenderEndpointId() => Invoke<string?>((enumerator, _) =>
    {
        if (enumerator is null || enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out nint pointer) < 0)
            return null;
        var device = Wrap<IMMDevice>(pointer);
        try { return EndpointId(device); }
        finally { Release(device); }
    });

    public bool TryGetMute(string endpointId, out bool muted)
    {
        int value = 0;
        bool ok = Invoke((enumerator, _) =>
            enumerator is not null && UseVolume(enumerator, endpointId, volume => volume.GetMute(out value) >= 0));
        muted = value != 0;
        return ok;
    }

    public bool TrySetMute(string endpointId, bool muted) => Invoke((enumerator, ready) =>
    {
        if (enumerator is null)
            return false;
        // Refuse new mutes if endpoint-change notifications are unavailable; always allow unmute recovery.
        if (muted && !ready)
            return false;
        return UseVolume(enumerator, endpointId, volume => volume.SetMute(muted ? 1 : 0, 0) >= 0);
    });

    private static bool UseVolume(IMMDeviceEnumerator enumerator, string endpointId, Func<IAudioEndpointVolume, bool> use)
    {
        fixed (char* id = endpointId)
        {
            if (enumerator.GetDevice(id, out nint pointer) < 0)
                return false;
            var device = Wrap<IMMDevice>(pointer);
            try
            {
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(in iid, InProc, 0, out nint instance) < 0)
                    return false;
                var volume = Wrap<IAudioEndpointVolume>(instance);
                try { return use(volume); }
                finally { Release(volume); }
            }
            finally { Release(device); }
        }
    }

    private T? Invoke<T>(Func<IMMDeviceEnumerator?, bool, T> operation)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed)
                return default;
            _requests.Add((enumerator, ready) =>
            {
                try { result.SetResult(operation(enumerator, ready)); }
                catch (COMException) { result.SetResult(default!); }
                catch (Exception ex) { result.SetException(ex); }
            });
        }
        return result.Task.GetAwaiter().GetResult();
    }

    private void Run()
    {
        IMMDeviceEnumerator? enumerator = null;
        nint unknown = 0, notify = 0;
        bool initialized = false, registered = false;

        void EnsureInitialized()
        {
            if (!initialized)
            {
                if (CoInitializeEx(0, 0) < 0)
                    return;
                initialized = true;
            }
            if (enumerator is null)
            {
                try { enumerator = CreateEnumerator(); }
                catch (COMException)
                {
                    enumerator = null;
                    _ready = false;
                    return;
                }
            }
            if (!registered)
            {
                try
                {
                    if (unknown == 0)
                    {
                        var notification = new DefaultRenderNotification(
                            () => DefaultRenderEndpointChanged?.Invoke(),
                            () => EndpointsChanged?.Invoke());
                        unknown = Wrappers.GetOrCreateComInterfaceForObject(notification, CreateComInterfaceFlags.None);
                    }
                    if (notify == 0)
                    {
                        Guid iid = typeof(IMMNotificationClient).GUID;
                        Check(Marshal.QueryInterface(unknown, in iid, out notify));
                    }
                    registered = enumerator.RegisterEndpointNotificationCallback(notify) >= 0;
                }
                catch (COMException)
                {
                    registered = false;
                }
            }
            _ready = enumerator is not null && registered;
        }

        try
        {
            EnsureInitialized();
            foreach (var request in _requests.GetConsumingEnumerable())
            {
                if (!_ready)
                    EnsureInitialized();
                request(enumerator, _ready);
            }
        }
        finally
        {
            _ready = false;
            if (registered && enumerator is not null)
                enumerator.UnregisterEndpointNotificationCallback(notify);
            if (notify != 0) Marshal.Release(notify);
            if (unknown != 0) Marshal.Release(unknown);
            Release(enumerator);
            if (initialized) CoUninitialize();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _requests.CompleteAdding();
        }
        _thread.Join();
        _requests.Dispose();
    }
}
