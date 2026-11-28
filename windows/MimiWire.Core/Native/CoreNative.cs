using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MimiWire.Core.Native;

public enum MwStatus : int { Ok = 0, InvalidArgument = -1, InvalidFrame = -2, BufferTooSmall = -3, CodecError = -4 }
public enum MwCodec : int { Opus = 1, Pcm16 = 2 }
public enum MwOpusApp : int { Audio = 0, LowDelay = 1 }

[StructLayout(LayoutKind.Sequential)]
public record struct MwEncoderConfig(
    MwCodec Codec, MwOpusApp OpusApp, ushort FrameMs, uint BitrateBps, byte RedDepth, byte StreamId, byte CfgEpoch);

[StructLayout(LayoutKind.Sequential)]
public record struct MwReceiverConfig(
    ushort TargetBufMs, ushort MinBufMs, ushort MaxBufMs, byte Adaptive, float GainDb, byte LimiterEnabled)
{
    public static MwReceiverConfig Balanced => new(40, 20, 120, 1, 0, 1);
}

[StructLayout(LayoutKind.Sequential)]
public record struct MwFrameHeader(
    byte VerType, byte Flags, byte StreamId, byte CfgEpoch, uint Seq, uint TsSamples, ushort PayloadLen, ushort Aux);

[StructLayout(LayoutKind.Sequential)]
public readonly record struct MwReceiverStats(
    float TargetBufMs, float ActualBufMs, float JitterMs, float DriftPpm, double ResampleRatio,
    ulong RxPackets, ulong RxLatePackets, ulong RxLostPackets, ulong RedRecovered, ulong PlcFrames,
    ulong Underruns, ulong Overruns, float PeakL, float PeakR);

internal sealed class EncoderHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
{
    protected override bool ReleaseHandle() { CoreNative.EncoderDestroy(handle); return true; }
}

internal sealed class ReceiverHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
{
    protected override bool ReleaseHandle() { CoreNative.ReceiverDestroy(handle); return true; }
}

internal static unsafe partial class CoreNative
{
    private const string Dll = "mimiwire_core.dll";

    [LibraryImport(Dll, EntryPoint = "mw_header_encode")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus HeaderEncode(in MwFrameHeader header, byte* output);
    [LibraryImport(Dll, EntryPoint = "mw_header_decode")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus HeaderDecode(byte* input, out MwFrameHeader header);
    [LibraryImport(Dll, EntryPoint = "mw_encoder_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial EncoderHandle EncoderCreate(in MwEncoderConfig cfg);
    [LibraryImport(Dll, EntryPoint = "mw_encoder_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void EncoderDestroy(nint enc);
    [LibraryImport(Dll, EntryPoint = "mw_encoder_reset")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void EncoderReset(EncoderHandle enc);
    [LibraryImport(Dll, EntryPoint = "mw_encoder_update_bitrate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus EncoderUpdateBitrate(EncoderHandle enc, uint bitrate);
    [LibraryImport(Dll, EntryPoint = "mw_encoder_update_opus_app")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus EncoderUpdateOpusApp(EncoderHandle enc, MwOpusApp app);
    [LibraryImport(Dll, EntryPoint = "mw_encoder_encode")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus EncoderEncode(EncoderHandle enc, float* pcm, uint frames, ulong timestamp,
        uint seq, out MwFrameHeader header, byte* payload, uint capacity);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial ReceiverHandle ReceiverCreate(in MwReceiverConfig cfg);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void ReceiverDestroy(nint rx);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_reset")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void ReceiverReset(ReceiverHandle rx);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_update_config")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus ReceiverUpdateConfig(ReceiverHandle rx, in MwReceiverConfig cfg);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_push_packet")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus ReceiverPush(ReceiverHandle rx, in MwFrameHeader header, byte* payload,
        uint length, ulong arrivalUs);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_process")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus ReceiverProcess(ReceiverHandle rx, ulong nowUs);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_pull_audio")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MwStatus ReceiverPull(nint rx, float* output, uint frames, ulong clock, ulong nowUs);
    [LibraryImport(Dll, EntryPoint = "mw_receiver_get_stats")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void ReceiverGetStats(ReceiverHandle rx, out MwReceiverStats stats);
}
