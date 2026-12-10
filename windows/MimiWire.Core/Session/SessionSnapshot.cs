using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public enum PairingState { Unpaired, PairingPending, Paired, Revoked }
public enum LinkState { Idle, Discovering, Connecting, Handshaking, Connected, Degraded, Reconnecting, Disconnected }
public enum PeerCaptureAuthState
{
    NotRequested, AwaitingUserConsent, Authorized, RevokedBySystem, RootUnavailable, ShellDaemonStarting,
    AuthorizedPersistent, NotGranted, Granted, DeniedPermanent
}
public enum StreamFlowState { Off, WaitingAuth, Starting, ActiveSilent, ActiveAudible, ErrorRecoverable, ErrorActionRequired }
public enum VirtualMicEndpointState { NotSelected, Disconnected, Unrecognized, Ready }
public enum RemoteConfigConfirmation { NotRequired, Pending, Confirmed, Rejected }

internal enum TrayStreamAction { Start, Stop }

internal readonly record struct TrayStreamCommand(string? SessionId, int StreamIndex, TrayStreamAction Action)
{
    internal static TrayStreamCommand From(SessionSnapshot snapshot, int index)
    {
        var flow = index switch
        {
            0 => snapshot.PhoneMedia,
            1 => snapshot.PhoneMic,
            2 => snapshot.PcSystem,
            3 => snapshot.PcMic,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
        bool started = flow is StreamFlowState.Starting or StreamFlowState.WaitingAuth or
            StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible;
        return new(snapshot.SessionId, index, started ? TrayStreamAction.Stop : TrayStreamAction.Start);
    }
}

public sealed record S1EndpointLost(string EndpointId, string? FriendlyName, bool FellBackToSystemDefault);

public readonly record struct SessionTrayState(LinkState LinkState, TransportKind? TransportKind,
    PcSpeakerRestorePendingReason RestorePendingReason, bool SpeakerMuteConflict, bool SpeakerMuted, string SelectedPresetId)
{
    internal static SessionTrayState From(SessionSnapshot s) => new(s.LinkState, s.TransportKind,
        s.PcSpeakerRestorePendingReason, s.PcSourceMuteConflictsWithStream1, s.PcSpeakerMutedByMimiWire, s.SelectedPresetId);
}

public readonly record struct AudioWaveformSample(float PhoneToPcRms, float PcToPhoneRms,
    float S1Rms, float S2Rms, float S3Rms, float S4Rms, bool HasActiveAudio)
{
    internal static AudioWaveformSample From(float s1, float s2, float s3, float s4, bool active)
    {
        (s1, s2, s3, s4) = (Clamp(s1), Clamp(s2), Clamp(s3), Clamp(s4));
        return new(Clamp(s1 + s3), Clamp(s2 + s4), s1, s2, s3, s4, active);
    }

    internal static float Stereo(float left, float right) =>
        Clamp(MathF.Sqrt((left * left + right * right) / 2));

    private static float Clamp(float rms) => float.IsNaN(rms) ? 0 : Math.Clamp(rms, 0, 1);
}

public sealed record ConnectedDevice(string DeviceId, string DeviceName, string Fingerprint);
public sealed record PairedDevice(string Fingerprint, string? Name, DateTimeOffset? LastConnectedAt, TransportKind? LastTransport);

public sealed record SessionSnapshot
{
    public PairingState PairingState { get; init; }
    public LinkState LinkState { get; init; }
    public PeerCaptureAuthState PeerCaptureState { get; init; }
    public StreamFlowState PhoneMedia { get; init; }
    public StreamFlowState PcSystem { get; init; }
    public StreamFlowState PhoneMic { get; init; }
    public StreamFlowState PcMic { get; init; }
    public OutputEndpointState OutputEndpointState { get; init; } = OutputEndpointState.FollowingDefault;
    public RenderEndpoint? ActiveOutputEndpoint { get; init; }
    public S1EndpointLost? S1EndpointLost { get; init; }
    public ConnectedDevice? ConnectedDevice { get; init; }
    public TransportKind? TransportKind { get; init; }
    public string? SasCode { get; init; }
    public string? PhoneMicProcessing { get; init; }
    public Guid? SasAttemptId { get; init; }
    public long? SasExpiresAtTimestamp { get; init; }
    public string? SessionId { get; init; }
    public byte ConfigEpoch { get; init; }
    public MwReceiverStats ReceiverStats { get; init; }
    public double? RttMs { get; init; }
    public long AuthFailures { get; init; }
    public long ReplaysDropped { get; init; }
    public long TxDroppedExpired { get; init; }
    public double TxWriteBlockP99Ms { get; init; }
    public float PeakL { get; init; }
    public float PeakR { get; init; }
    public bool LocalMuted { get; init; }
    public float LocalVolume { get; init; } = 1.0f;
    public bool MutePcSpeakersWhenStreaming { get; init; }
    public bool PcSpeakerMutedByMimiWire { get; init; }
    public bool PcSpeakerRestorePending { get; init; }
    public PcSpeakerRestorePendingReason PcSpeakerRestorePendingReason { get; init; }
    public bool PcSourceMuteConflictsWithStream1 { get; init; }
    public float PcPeakL { get; init; }
    public float PcPeakR { get; init; }
    public float PcMicPeakL { get; init; }
    public float PcMicPeakR { get; init; }
    public string? SelectedPcMicEndpointId { get; init; }
    public float MicPeakL { get; init; }
    public float MicPeakR { get; init; }
    public bool MicMuted { get; init; }
    public float MicVolume { get; init; } = 1.0f;
    public OutputEndpointState MicOutputEndpointState { get; init; } = OutputEndpointState.EndpointMissing;
    public RenderEndpoint? ActiveMicEndpoint { get; init; }
    public VirtualMicEndpointState VirtualMicEndpointState { get; init; }
    public string? SelectedVirtualMicEndpointId { get; init; }
    public PeerCaptureAuthState PeerMicAuthState { get; init; } = PeerCaptureAuthState.NotGranted;
    public MwReceiverStats MicReceiverStats { get; init; }
    public AudioStreamConfig? PcAudioConfig { get; init; }
    public AudioStreamConfig? PcMicConfig { get; init; }
    public AudioStreamConfig? PhoneMediaConfig { get; init; }
    public AudioStreamConfig? PhoneMicConfig { get; init; }
    public string ActivePresetId { get; init; } = "balanced";
    public string SelectedPresetId => ActivePresetId;
    public RemoteConfigConfirmation S1ConfigConfirmation { get; init; }
    public RemoteConfigConfirmation S3ConfigConfirmation { get; init; }
    public string StatusMessage { get; init; } = "Idle";
}
