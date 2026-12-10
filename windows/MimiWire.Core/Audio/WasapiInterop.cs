using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace MimiWire.Core.Audio;

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct WaveFormat
{
    internal ushort FormatTag, Channels;
    internal uint SamplesPerSec, AvgBytesPerSec;
    internal ushort BlockAlign, BitsPerSample, ExtraSize;

    internal static WaveFormat StereoFloat => new()
    {
        FormatTag = 3, Channels = 2, SamplesPerSec = 48000, AvgBytesPerSec = 384000,
        BlockAlign = 8, BitsPerSample = 32
    };
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PropertyKey(Guid Format, uint Id);

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] internal ushort Type;
    [FieldOffset(8)] internal nint String;
    [FieldOffset(8)] internal int BlobSize;
    [FieldOffset(16)] internal nint BlobData;
}

[GeneratedComInterface]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal partial interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int flow, uint stateMask, out nint devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out nint device);
    [PreserveSig] unsafe int GetDevice(char* id, out nint device);
    [PreserveSig] int RegisterEndpointNotificationCallback(nint notify);
    [PreserveSig] int UnregisterEndpointNotificationCallback(nint notify);
}

[GeneratedComInterface]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
internal partial interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out nint device);
}

[GeneratedComInterface]
[Guid("1BE09788-6894-4089-8586-9A2A6C265AC5")]
internal partial interface IMMEndpoint
{
    [PreserveSig] int GetDataFlow(out int flow);
}

[GeneratedComInterface]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal partial interface IMMDevice
{
    [PreserveSig] int Activate(in Guid iid, uint classContext, nint activation, out nint instance);
    [PreserveSig] int OpenPropertyStore(uint access, out nint store);
    [PreserveSig] int GetId(out nint id);
    [PreserveSig] int GetState(out uint state);
}

[GeneratedComInterface]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
internal unsafe partial interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged(char* id, uint state);
    [PreserveSig] int OnDeviceAdded(char* id);
    [PreserveSig] int OnDeviceRemoved(char* id);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, char* id);
    [PreserveSig] int OnPropertyValueChanged(char* id, PropertyKey key);
}

[GeneratedComInterface]
[Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
internal partial interface IAudioEndpointVolume
{
    [PreserveSig] int RegisterControlChangeNotify(nint notify);
    [PreserveSig] int UnregisterControlChangeNotify(nint notify);
    [PreserveSig] int GetChannelCount(out uint count);
    [PreserveSig] int SetMasterVolumeLevel(float decibels, nint eventContext);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, nint eventContext);
    [PreserveSig] int GetMasterVolumeLevel(out float decibels);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    [PreserveSig] int SetChannelVolumeLevel(uint channel, float decibels, nint eventContext);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, nint eventContext);
    [PreserveSig] int GetChannelVolumeLevel(uint channel, out float decibels);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
    [PreserveSig] int SetMute(int muted, nint eventContext);
    [PreserveSig] int GetMute(out int muted);
}

[GeneratedComInterface]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
internal partial interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out PropertyKey key);
    [PreserveSig] int GetValue(in PropertyKey key, out PropVariant value);
}

[GeneratedComInterface]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
internal unsafe partial interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint flags, long duration, long periodicity, WaveFormat* format, nint session);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, WaveFormat* format, nint closest);
    [PreserveSig] int GetMixFormat(out WaveFormat* format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(nint handle);
    [PreserveSig] int GetService(in Guid iid, out nint service);
}

[GeneratedComInterface]
[Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA")]
internal unsafe partial interface IAudioClient2 : IAudioClient
{
    [PreserveSig] int IsOffloadCapable(int category, out int capable);
    [PreserveSig] int SetClientProperties(nint properties);
    [PreserveSig] int GetBufferSizeLimits(nint format, int isEventDriven, out long minimum, out long maximum);
}

[GeneratedComInterface]
[Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42")]
internal unsafe partial interface IAudioClient3 : IAudioClient2
{
    [PreserveSig] int GetSharedModeEnginePeriod(WaveFormat* format, out uint normal, out uint fundamental,
        out uint min, out uint max);
    [PreserveSig] int GetCurrentSharedModeEnginePeriod(out WaveFormat* format, out uint period);
    [PreserveSig] int InitializeSharedAudioStream(uint flags, uint period, WaveFormat* format, nint session);
}

[GeneratedComInterface]
[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
internal unsafe partial interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out float* buffer);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}

[GeneratedComInterface]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
internal unsafe partial interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out float* buffer, out uint frames, out uint flags, nint position, nint qpc);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

[GeneratedComInterface]
[Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
internal partial interface IActivateAudioInterfaceCompletionHandler
{
    [PreserveSig] int ActivateCompleted(nint operation);
}

[GeneratedComInterface]
[Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
internal partial interface IAgileObject { }

[GeneratedComInterface]
[Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
internal partial interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig] int GetActivateResult(out int result, out nint instance);
}

[GeneratedComInterface]
[Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7")]
internal partial interface IAudioClock
{
    [PreserveSig] int GetFrequency(out ulong frequency);
    [PreserveSig] int GetPosition(out ulong position, out ulong qpc100ns);
    [PreserveSig] int GetCharacteristics(out uint characteristics);
}

internal static unsafe partial class WasapiInterop
{
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    internal static readonly StrategyBasedComWrappers Wrappers = new();
    internal const int NotFound = unchecked((int)0x80070490);
    internal const int DeviceInvalidated = unchecked((int)0x88890004);
    internal const uint Active = 1;
    internal const uint InProc = 1;
    internal const int Render = 0;
    internal const int Capture = 1;
    internal const int Multimedia = 1;
    internal const int Communications = 2;

    [LibraryImport("ole32.dll")]
    internal static partial int CoInitializeEx(nint reserved, uint coinit);
    [LibraryImport("ole32.dll")]
    internal static partial void CoUninitialize();
    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
    [LibraryImport("ole32.dll")]
    internal static partial int PropVariantClear(ref PropVariant value);
    [LibraryImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint AvSetMmThreadCharacteristics(string name, out uint task);
    [LibraryImport("avrt.dll")]
    internal static partial int AvRevertMmThreadCharacteristics(nint handle);
    [LibraryImport("kernel32.dll")]
    internal static partial uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint timeout);

    internal static IMMDeviceEnumerator CreateEnumerator()
        => CreateComInstance<IMMDeviceEnumerator>(EnumeratorClass);

    internal static T CreateComInstance<T>(Guid clsid) where T : class
    {
        Guid iid = typeof(T).GUID;
        Check(CoCreateInstance(in clsid, 0, InProc, in iid, out nint instance));
        return Wrap<T>(instance);
    }

    internal static string EndpointId(IMMDevice device)
    {
        Check(device.GetId(out nint id));
        try { return Marshal.PtrToStringUni(id)!; }
        finally { Marshal.FreeCoTaskMem(id); }
    }

    internal static string FriendlyName(IMMDevice device, string id) =>
        ReadDeviceString(device, new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14)) ?? id;

    internal static string? AdapterName(IMMDevice device) =>
        ReadDeviceString(device, new(new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), 2));

    private static string? ReadDeviceString(IMMDevice device, PropertyKey key)
    {
        Check(device.OpenPropertyStore(0, out nint properties));
        var store = Wrap<IPropertyStore>(properties);
        PropVariant value = default;
        try
        {
            Check(store.GetValue(in key, out value));
            return value.Type == 31 ? Marshal.PtrToStringUni(value.String) : null;
        }
        finally
        {
            PropVariantClear(ref value);
            Release(store);
        }
    }

    internal static T Wrap<T>(nint instance) where T : class
    {
        try { return (T)Wrappers.GetOrCreateObjectForComInstance(instance, CreateObjectFlags.UniqueInstance); }
        finally { Marshal.Release(instance); }
    }

    internal static void Release(object? instance) => (instance as ComObject)?.FinalRelease();

    internal static void Check(int hr)
    {
        if (hr < 0)
            throw new COMException($"WASAPI returned 0x{hr:X8}.", hr);
    }
}
