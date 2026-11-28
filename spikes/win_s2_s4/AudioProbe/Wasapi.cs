using System.Runtime.InteropServices;

namespace AudioProbe;

internal static unsafe class Wasapi
{
    internal static readonly Guid Client = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    internal static readonly Guid Client3 = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    internal static readonly Guid RenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    internal static readonly Guid CaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    internal static readonly Guid Clock = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    internal static readonly Guid Agile = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid EnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");

    internal const uint EventCallback = 0x00040000;
    internal const uint LoopbackFlags = 0x00020000 | 0x80000000 | 0x08000000;
    internal const uint Silent = 0x2;
    private const int ClsctxInprocServer = 1;

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int CoInitializeEx(nint reserved, uint coinit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, int context, in Guid iid, out nint result);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant value);

    [DllImport("mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(string path, in Guid iid, in PropVariant parameters,
        nint handler, out nint operation);

    internal static int CreateEnumerator(out nint instance) =>
        CoCreateInstance(in EnumeratorClass, 0, ClsctxInprocServer, in EnumeratorInterface, out instance);

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];

    // Native vtable slots include the three IUnknown methods and inherited slots.
    internal static int EnumEndpoints(nint enumerator, int flow, nint* collection) => // IMMDeviceEnumerator
        ((delegate* unmanaged[Stdcall]<nint, int, uint, nint*, int>)Slot(enumerator, 3))(enumerator, flow, 1, collection);
    internal static int GetDefaultEndpoint(nint enumerator, int flow, int role, nint* device) =>
        ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Slot(enumerator, 4))(enumerator, flow, role, device);
    internal static int Count(nint collection, uint* count) => // IMMDeviceCollection
        ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(collection, 3))(collection, count);
    internal static int Item(nint collection, uint index, nint* device) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(collection, 4))(collection, index, device);
    internal static int Activate(nint device, Guid iid, nint* client) => // IMMDevice
        ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Slot(device, 3))(device, &iid, ClsctxInprocServer, 0, client);

    internal static string EndpointId(nint device)
    {
        nint id = 0;
        Check("IMMDevice.GetId", ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(device, 5))(device, &id));
        try { return Marshal.PtrToStringUni(id)!; }
        finally { Marshal.FreeCoTaskMem(id); }
    }

    internal static string FriendlyName(nint device)
    {
        nint store = 0;
        Check("IMMDevice.OpenPropertyStore",
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(device, 4))(device, 0, &store));
        using var storeOwner = new ComOwner(store);
        var key = new PropertyKey(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
        PropVariant value = default;
        try
        {
            Check("IPropertyStore.GetValue",
                ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)Slot(store, 5))(store, &key, &value));
            return value.Type == 31 ? Marshal.PtrToStringUni(value.String)! : ""; // VT_LPWSTR
        }
        finally { PropVariantClear(ref value); }
    }

    internal static int GetMixFormat(nint client, WaveFormat** format) => // IAudioClient
        ((delegate* unmanaged[Stdcall]<nint, WaveFormat**, int>)Slot(client, 8))(client, format);
    internal static int Initialize(nint client, uint flags, WaveFormat* format) =>
        ((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormat*, nint, int>)Slot(client, 3))(
            client, 0, flags, 0, 0, format, 0);
    internal static int GetBufferSize(nint client, uint* frames) =>
        ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 4))(client, frames);
    internal static int GetPadding(nint client, uint* frames) =>
        ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 6))(client, frames);
    internal static int Start(nint client) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 10))(client);
    internal static int Stop(nint client) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 11))(client);
    internal static int SetEventHandle(nint client, nint handle) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(client, 13))(client, handle);
    internal static int GetService(nint client, Guid iid, nint* service) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(client, 14))(client, &iid, service);

    internal static int GetEnginePeriod(nint client, WaveFormat* format, EnginePeriod* period) => // IAudioClient3
        ((delegate* unmanaged[Stdcall]<nint, WaveFormat*, uint*, uint*, uint*, uint*, int>)Slot(client, 18))(
            client, format, &period->Default, &period->Fundamental, &period->Min, &period->Max);
    internal static int InitializeSharedAudioStream(nint client, uint flags, uint frames, WaveFormat* format) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, WaveFormat*, nint, int>)Slot(client, 20))(
            client, flags, frames, format, 0);

    internal static int RenderSilence(nint render, uint frames, out int releaseHr) // IAudioRenderClient
    {
        nint data = 0;
        int getHr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(render, 3))(render, frames, &data);
        releaseHr = getHr < 0 ? getHr : ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(render, 4))(
            render, frames, Silent);
        return getHr;
    }

    internal static int ClockFrequency(nint clock, ulong* frequency) => // IAudioClock
        ((delegate* unmanaged[Stdcall]<nint, ulong*, int>)Slot(clock, 3))(clock, frequency);
    internal static int ClockPosition(nint clock, ClockSample* sample) =>
        ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)Slot(clock, 4))(clock, &sample->Position, &sample->Qpc100ns);

    internal static int NextPacket(nint capture, uint* frames) => // IAudioCaptureClient
        ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(capture, 5))(capture, frames);
    internal static int CaptureBuffer(nint capture, uint* frames, uint* flags)
    {
        nint data = 0;
        return ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, nint, nint, int>)Slot(capture, 3))(
            capture, &data, frames, flags, 0, 0);
    }
    internal static int ReleaseCaptureBuffer(nint capture, uint frames) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(capture, 4))(capture, frames);

    internal static int ActivateExclusionLoopback(uint pid, nint handler, out nint operation)
    {
        var parameters = new ActivationParams(1, pid, 1); // PROCESS_LOOPBACK, EXCLUDE_TARGET_PROCESS_TREE
        var blob = new PropVariant { Type = 65, BlobSize = sizeof(ActivationParams), BlobData = (nint)(&parameters) };
        return ActivateAudioInterfaceAsync("VAD\\Process_Loopback", in Client, in blob, handler, out operation);
    }

    internal static (int GetResult, int Activation, nint Client) GetActivateResult(nint operation)
    {
        int activation = 0;
        nint client = 0;
        int result = ((delegate* unmanaged[Stdcall]<nint, int*, nint*, int>)Slot(operation, 3))(operation, &activation, &client);
        return (result, activation, client);
    }

    internal static void Check(string call, int hr)
    {
        if (hr < 0)
            throw new COMException($"{call} returned {Hex(hr)}", hr);
    }

    internal static string Hex(int hr) => $"0x{hr:X8}";

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal uint SampleRate, BytesPerSecond;
        internal ushort BlockAlign, Bits, ExtraSize;

        internal static WaveFormat StereoFloat48k => new()
        {
            Tag = 3, Channels = 2, SampleRate = 48000, BytesPerSecond = 384000, BlockAlign = 8, Bits = 32
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EnginePeriod { internal uint Default, Fundamental, Min, Max; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ClockSample { internal ulong Position, Qpc100ns; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid Format, uint Id);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ActivationParams(int Type, uint Pid, int Mode);

    // PROPVARIANT x64 layout, including BLOB's pointer alignment.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal nint String;
        [FieldOffset(8)] internal int BlobSize;
        [FieldOffset(16)] internal nint BlobData;
    }
}

internal readonly struct ComOwner(nint handle) : IDisposable
{
    public void Dispose()
    {
        if (handle != 0)
            Marshal.Release(handle);
    }
}

[ComVisible(true)]
[Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceCompletionHandler
{
    [PreserveSig]
    int ActivateCompleted(nint operation);
}

[ComVisible(true)]
[Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAgileObject { }

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    // The event has no affinity. The caller reads the activation result from its owned operation.
    internal readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int ActivateCompleted(nint operation)
    {
        Completed.TrySetResult();
        return 0;
    }
}
