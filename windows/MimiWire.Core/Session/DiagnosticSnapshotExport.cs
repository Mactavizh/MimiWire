using System.IO.Compression;
using System.Text.Json;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public sealed record DiagnosticSnapshotExport(string BuildVersion, TransportKind? TransportKind, LinkState LinkState,
    double? RttMs, long AuthFailures, long ReplaysDropped, long TxDroppedExpired, double? TxWriteBlockP99Ms,
    DiagnosticStreamExport S1, DiagnosticStreamExport S2, DiagnosticStreamExport S3, DiagnosticStreamExport S4)
{
    public static DiagnosticSnapshotExport Create(SessionSnapshot snapshot, Version buildVersion) =>
        new(buildVersion.ToString(), snapshot.TransportKind, snapshot.LinkState, Finite(snapshot.RttMs),
            snapshot.AuthFailures, snapshot.ReplaysDropped, snapshot.TxDroppedExpired, Finite(snapshot.TxWriteBlockP99Ms),
            DiagnosticStreamExport.From(snapshot.PhoneMedia, snapshot.PhoneMediaConfig, snapshot.ReceiverStats),
            DiagnosticStreamExport.From(snapshot.PcSystem, snapshot.PcAudioConfig),
            DiagnosticStreamExport.From(snapshot.PhoneMic, snapshot.PhoneMicConfig, snapshot.MicReceiverStats),
            DiagnosticStreamExport.From(snapshot.PcMic, snapshot.PcMicConfig));

    public static async Task WriteZipAsync(Stream destination, SessionSnapshot snapshot, Version buildVersion,
        CancellationToken ct = default)
    {
        using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        using var entry = archive.CreateEntry("snapshot.json").Open();
        await JsonSerializer.SerializeAsync(entry, Create(snapshot, buildVersion), JsonOptions, ct).ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static double? Finite(double? value) => value is double number && double.IsFinite(number) ? number : null;
}

public sealed record DiagnosticStreamExport(bool IsActive, DiagnosticAudioConfig? Config, DiagnosticReceiverStats? Receiver)
{
    internal static DiagnosticStreamExport From(StreamFlowState flow, AudioStreamConfig? config, MwReceiverStats? receiver = null) =>
        new(flow is StreamFlowState.ActiveAudible or StreamFlowState.ActiveSilent,
            config is null ? null : new(config.Codec is "opus" or "pcm16" ? config.Codec : null, config.FrameMs,
            config.BitrateKbps, config.RedDepth, config.Mode is "audio" or "lowdelay" ? config.Mode : null, config.ConfigEpoch),
            receiver is { } stats ? DiagnosticReceiverStats.From(stats) : null);
}

public sealed record DiagnosticAudioConfig(string? Codec, int FrameMs, int BitrateKbps, int RedDepth, string? Mode, byte ConfigEpoch);

public sealed record DiagnosticReceiverStats(double? TargetBufMs, double? ActualBufMs, double? JitterMs,
    double? DriftPpm, double? ResampleRatio, ulong RxPackets, ulong RxLatePackets, ulong RxLostPackets,
    ulong RedRecovered, ulong PlcFrames, ulong Underruns, ulong Overruns)
{
    internal static DiagnosticReceiverStats From(MwReceiverStats stats) => new(
        DiagnosticSnapshotExport.Finite(stats.TargetBufMs), DiagnosticSnapshotExport.Finite(stats.ActualBufMs),
        DiagnosticSnapshotExport.Finite(stats.JitterMs), DiagnosticSnapshotExport.Finite(stats.DriftPpm),
        DiagnosticSnapshotExport.Finite(stats.ResampleRatio), stats.RxPackets, stats.RxLatePackets, stats.RxLostPackets,
        stats.RedRecovered, stats.PlcFrames, stats.Underruns, stats.Overruns);
}
