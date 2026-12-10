using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using static MimiWire.Core.Audio.WasapiInterop;

namespace MimiWire.Core.Audio;

internal readonly record struct DefaultAudioEndpoint(int Flow, int Role, string Id, bool IsVbCable = false);

internal interface IDefaultAudioDeviceRestorer
{
    IReadOnlyList<DefaultAudioEndpoint> CaptureDefaults();
    int RestoreDefaults(IReadOnlyList<DefaultAudioEndpoint> snapshot, bool uninstalling);
}

internal sealed class DefaultAudioDeviceRestorer : IDefaultAudioDeviceRestorer
{
    private static readonly Guid PolicyConfigClass = new("870af99c-171d-4f9e-af0d-e63df40c2bc9");

    internal static bool IsVbCable(string? adapterName) =>
        string.Equals(adapterName, "VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<DefaultAudioEndpoint> CaptureDefaults()
    {
        Check(CoInitializeEx(0, 0));
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = CreateEnumerator();
            var snapshot = new List<DefaultAudioEndpoint>(6);
            foreach (int flow in new[] { Render, Capture })
            foreach (int role in new[] { 0, Multimedia, Communications })
                if (ReadDefault(enumerator, flow, role, identifyCable: true) is { } endpoint)
                    snapshot.Add(endpoint);
            return snapshot;
        }
        finally
        {
            Release(enumerator);
            CoUninitialize();
        }
    }

    public int RestoreDefaults(IReadOnlyList<DefaultAudioEndpoint> snapshot, bool uninstalling)
    {
        Check(CoInitializeEx(0, 0));
        IMMDeviceEnumerator? enumerator = null;
        IPolicyConfig? policy = null;
        try
        {
            enumerator = CreateEnumerator();
            return RestoreDefaults(snapshot, uninstalling,
                (flow, role) => ReadDefault(enumerator, flow, role, identifyCable: true),
                id => IsActive(enumerator, id), endpoint =>
                {
                    policy ??= CreateComInstance<IPolicyConfig>(PolicyConfigClass);
                    Check(policy.SetDefaultEndpoint(endpoint.Id, endpoint.Role));
                });
        }
        finally
        {
            Release(policy);
            Release(enumerator);
            CoUninitialize();
        }
    }

    internal static int RestoreDefaults(IReadOnlyList<DefaultAudioEndpoint> snapshot, bool uninstalling,
        Func<int, int, DefaultAudioEndpoint?> getCurrent, Func<string, bool> isActive, Action<DefaultAudioEndpoint> setDefault)
    {
        int failed = 0;
        foreach (var endpoint in snapshot)
        {
            try
            {
                var current = getCurrent(endpoint.Flow, endpoint.Role);
                // Keep a different physical device or another virtual device selected after setup began.
                if (current is { } selected && (!selected.IsVbCable ||
                    string.Equals(selected.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase))) continue;
                if (!isActive(endpoint.Id))
                {
                    if (!uninstalling || !endpoint.IsVbCable) failed++;
                    continue;
                }
                setDefault(endpoint);
            }
            catch (COMException) { failed++; }
        }
        return failed;
    }

    internal static bool HasActiveVbCableCapture()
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
            for (uint index = 0; index < count; index++)
            {
                Check(collection.Item(index, out nint pointer));
                var device = Wrap<IMMDevice>(pointer);
                try { if (IsVbCable(AdapterName(device))) return true; }
                catch (COMException error) when (error.HResult is NotFound or DeviceInvalidated) { }
                finally { Release(device); }
            }
            return false;
        }
        finally
        {
            Release(collection);
            Release(enumerator);
            CoUninitialize();
        }
    }

    private static DefaultAudioEndpoint? ReadDefault(IMMDeviceEnumerator enumerator, int flow, int role, bool identifyCable = false)
    {
        int result = enumerator.GetDefaultAudioEndpoint(flow, role, out nint pointer);
        if (result == NotFound) return null;
        Check(result);
        var device = Wrap<IMMDevice>(pointer);
        try { return new(flow, role, EndpointId(device), identifyCable && IsVbCable(AdapterName(device))); }
        finally { Release(device); }
    }

    private static unsafe bool IsActive(IMMDeviceEnumerator enumerator, string id)
    {
        nint pointer;
        int result;
        fixed (char* endpointId = id)
            result = enumerator.GetDevice(endpointId, out pointer);
        if (result is NotFound or DeviceInvalidated) return false;
        Check(result);
        var device = Wrap<IMMDevice>(pointer);
        try { return device.GetState(out uint state) >= 0 && (state & Active) != 0; }
        finally { Release(device); }
    }
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
internal partial interface IPolicyConfig
{
    // The preceding methods preserve the native IPolicyConfig vtable order.
    [PreserveSig] int GetMixFormat(string id, nint format);
    [PreserveSig] int GetDeviceFormat(string id, int isDefault, nint format);
    [PreserveSig] int ResetDeviceFormat(string id);
    [PreserveSig] int SetDeviceFormat(string id, nint endpointFormat, nint mixFormat);
    [PreserveSig] int GetProcessingPeriod(string id, int isDefault, nint period, nint minimum);
    [PreserveSig] int SetProcessingPeriod(string id, nint period);
    [PreserveSig] int GetShareMode(string id, nint mode);
    [PreserveSig] int SetShareMode(string id, nint mode);
    [PreserveSig] int GetPropertyValue(string id, int fxStore, nint key, nint value);
    [PreserveSig] int SetPropertyValue(string id, int fxStore, nint key, nint value);
    [PreserveSig] int SetDefaultEndpoint(string id, int role);
}
