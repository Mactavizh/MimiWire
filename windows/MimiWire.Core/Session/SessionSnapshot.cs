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

public sealed record ConnectedDevice(string DeviceId, string DeviceName, string Fingerprint);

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
    public ConnectedDevice? ConnectedDevice { get; init; }
    public TransportKind? TransportKind { get; init; }
    public string? SasCode { get; init; }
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
    public PeerCaptureAuthState PeerMicAuthState { get; init; } = PeerCaptureAuthState.NotGranted;
    public MwReceiverStats MicReceiverStats { get; init; }
    public AudioStreamConfig? PcAudioConfig { get; init; }
    public AudioStreamConfig? PcMicConfig { get; init; }
    public AudioStreamConfig? PhoneMediaConfig { get; init; }
    public AudioStreamConfig? PhoneMicConfig { get; init; }
    public string ActivePresetId { get; init; } = "balanced";
    public string StatusMessage { get; init; } = "Idle";
}
