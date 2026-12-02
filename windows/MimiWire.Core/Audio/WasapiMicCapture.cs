using System.Runtime.InteropServices;
using static MimiWire.Core.Audio.WasapiInterop;

namespace MimiWire.Core.Audio;

public sealed record CaptureEndpoint(string EndpointId, string FriendlyName, bool IsDefault, uint MixSampleRate,
    ushort MixChannels);

internal sealed unsafe class WasapiMicCapture : WasapiCapture
{
    private const uint EventCallback = 0x00040000;
    private readonly string? _endpointId;

    internal WasapiMicCapture(string? endpointId, bool syntheticTone = false, ulong mediaDeadlineUs = 30_000)
        : base(syntheticTone, mediaDeadlineUs)
    {
        _endpointId = endpointId;
        StartCapture("MimiWire WASAPI microphone", ConvertFlags | EventCallback, eventDriven: true);
    }

    public static Task<IReadOnlyList<CaptureEndpoint>> EnumerateEndpointsAsync(CancellationToken ct = default) =>
        Task.Run(() => Enumerate(ct), ct);

    private static IReadOnlyList<CaptureEndpoint> Enumerate(CancellationToken ct)
    {
        Check(CoInitializeEx(0, 0));
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CreateEnumerator();
            string? communications = DefaultId(enumerator, Communications);
            string? multimedia = DefaultId(enumerator, Multimedia);
            Check(enumerator.EnumAudioEndpoints(Capture, Active, out nint devices));
            collection = Wrap<IMMDeviceCollection>(devices);
            Check(collection.GetCount(out uint count));
            var endpoints = new List<CaptureEndpoint>();
            for (uint i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                Check(collection.Item(i, out nint pointer));
                var device = Wrap<IMMDevice>(pointer);
                IAudioClient? client = null;
                try
                {
                    string id = EndpointId(device);
                    string name = FriendlyName(device, id);
                    client = ActivateDevice(device);
                    Check(client.GetMixFormat(out WaveFormat* format));
                    try
                    {
                        bool isDefault = string.Equals(id, communications, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(id, multimedia, StringComparison.OrdinalIgnoreCase);
                        endpoints.Add(new CaptureEndpoint(id, name, isDefault, format->SamplesPerSec, format->Channels));
                    }
                    finally { Marshal.FreeCoTaskMem((nint)format); }
                }
                catch (COMException ex) when (ex.HResult is DeviceInvalidated or NotFound)
                {
                    // The endpoint disappeared after enumeration.
                }
                finally
                {
                    Release(client);
                    Release(device);
                }
            }
            ct.ThrowIfCancellationRequested();
            return endpoints.AsReadOnly();
        }
        finally
        {
            Release(collection);
            Release(enumerator);
            CoUninitialize();
        }
    }

    protected override IAudioClient Activate()
    {
        var enumerator = CreateEnumerator();
        IMMDevice? device = null;
        try
        {
            nint pointer;
            if (_endpointId is null)
                Check(enumerator.GetDefaultAudioEndpoint(Capture, Multimedia, out pointer));
            else
            {
                fixed (char* id = _endpointId)
                    Check(enumerator.GetDevice(id, out pointer));
            }
            device = Wrap<IMMDevice>(pointer);
            return ActivateDevice(device);
        }
        finally
        {
            Release(device);
            Release(enumerator);
        }
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int role)
    {
        int result = enumerator.GetDefaultAudioEndpoint(Capture, role, out nint pointer);
        if (result == NotFound)
            return null;
        Check(result);
        var device = Wrap<IMMDevice>(pointer);
        try { return EndpointId(device); }
        finally { Release(device); }
    }

    private static IAudioClient ActivateDevice(IMMDevice device)
    {
        Guid iid = typeof(IAudioClient).GUID;
        Check(device.Activate(in iid, InProc, 0, out nint pointer));
        return Wrap<IAudioClient>(pointer);
    }
}
