using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public readonly record struct AudioSettingsApplyResult(bool Saved, bool AppliedLocally, Exception? Error);

public sealed partial class MimiWireClientSession
{
    private Connection? _activeConnection;
    private PcAudioSender? _pcSender;
    private PcAudioSender? _pcMicSender;
    private Task _pcStop = Task.CompletedTask;
    private Task _pcMicStop = Task.CompletedTask;
    private string? _micEndpointId;
    private WasapiRenderer? _micRenderer;
    private Task? _micSelection;
    private EndpointStatus _micEndpoint = new(OutputEndpointState.EndpointMissing, null);
    private Task? _pcMuteReconciliation;
    private bool _pcMuteReconcileRequested;
    private bool _profileApplyPending;

    private sealed class PcAudioSender(Connection connection, bool mic, bool syntheticTone, string? endpointId)
    {
        internal readonly Connection Connection = connection;
        internal readonly bool Mic = mic;
        internal readonly byte StreamId = mic ? (byte)4 : (byte)2;
        internal readonly bool SyntheticTone = syntheticTone;
        internal readonly WasapiCapture Capture = mic
            ? new WasapiMicCapture(endpointId, syntheticTone, connection.Transport.MediaDeadlineUs)
            : new WasapiLoopbackCapture(syntheticTone, connection.Transport.MediaDeadlineUs);
        internal readonly float[] Samples = new float[960 * 2];
        internal readonly byte[] Payload = new byte[FrameCodec.Budget(connection.Transport.KeepaliveLink)];
        internal CoreEncoder? Encoder;
        internal AudioStreamConfig? Config;
        internal Task Initialization = Task.CompletedTask;
        internal Task ControlWritten = Task.CompletedTask;
        internal bool SyncPending = true;
        internal ulong LastAudibleUs;
        internal ulong NextTimestamp;
    }

    private sealed class IncomingAudio
    {
        internal AudioStreamConfig? Config;
        // Owned by this connection. Waiting for authorization must not discard a preselection.
        internal AudioStreamConfig? PresetOnOpen;
        internal AudioStreamConfig? PendingPresetProposal;
        internal bool Receiving;
        internal bool Requested;
        internal bool OutputBlocked;
        internal AudioStreamConfig? SentPresetProposal;
        internal ulong LastAudibleUs;
    }

    public AudioSettings GetAudioSettings()
    {
        lock (_sync) return _audioSettings;
    }

    public async Task ApplyAudioSettingsAsync(AudioSettings settings, CancellationToken ct = default)
    {
        var result = await ApplySettingsCoreAsync(settings, reapplyProfile: true, ActiveConnectionId, ct).ConfigureAwait(false);
        if (result.Error is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    public Task<AudioSettingsApplyResult> ApplyAudioSettingsWithResultAsync(AudioSettings settings,
        CancellationToken ct = default)
    {
        lock (_sync)
        {
            bool changed = EncodingProfileChanged(_audioSettings, settings);
            return ApplySettingsCoreAsync(settings, changed, _activeConnection?.Id, ct);
        }
    }

    private static bool EncodingProfileChanged(AudioSettings previous, AudioSettings settings) =>
        previous.ActivePreset != settings.ActivePreset ||
        settings.ActivePreset == "custom" && !settings.Custom.HasSameEncoding(previous.Custom);

    private static bool ReceiverProfileChanged(AudioSettings previous, AudioSettings settings, TransportKind? kind) =>
        AudioPresets.Receiver(previous, kind) != AudioPresets.Receiver(settings, kind);

    internal Task<AudioSettingsApplyResult> ApplySettingsCoreAsync(AudioSettings settings, bool reapplyProfile,
        long? expectedConnectionId, CancellationToken ct) => Task.Run(async () =>
    {
        bool saved = false;
        try
        {
            Task reconciliation;
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                var previous = _audioSettings;
                var connection = _activeConnection;
                var kind = connection?.Kind ?? TransportKind.LanUdp;
                var config = AudioPresets.ResolveForTransport(settings, kind);
                bool applyLive = reapplyProfile && expectedConnectionId is not null && connection?.Id == expectedConnectionId;
                bool updateReceiver = applyLive || _profileApplyPending ||
                    ReceiverProfileChanged(previous, settings, connection?.Kind);
                _settingsStore.Save(settings);
                saved = true;
                _audioSettings = settings;
                _settingsDirty = false;
                bool localVolumeChanged = settings.PhoneMediaVolume != previous.PhoneMediaVolume;
                bool micVolumeChanged = settings.PhoneMicVolume != previous.PhoneMicVolume;
                if (localVolumeChanged)
                    _pump.Gain = settings.PhoneMediaVolume;
                if (micVolumeChanged)
                    _micPump.Gain = settings.PhoneMicVolume;
                _renderer?.SetDisconnectBehavior(settings.ExplicitOutputDisconnectBehavior);
                Publish(s => s with
                {
                    ActivePresetId = settings.ActivePreset,
                    LocalVolume = localVolumeChanged ? settings.PhoneMediaVolume : s.LocalVolume,
                    MicVolume = micVolumeChanged ? settings.PhoneMicVolume : s.MicVolume,
                    MutePcSpeakersWhenStreaming = settings.MutePcSpeakersWhenStreaming
                });
                reconciliation = ReconcilePcSpeakerMute();
                if (updateReceiver)
                {
                    _profileApplyPending = true;
                    var receiver = AudioPresets.Receiver(settings, connection?.Kind);
                    if (_updateProfileReceiver(_receiver, receiver) != MwStatus.Ok ||
                        _updateProfileReceiver(_micReceiver, receiver) != MwStatus.Ok)
                        throw new ArgumentException("The audio receiver rejected this profile.", nameof(settings));
                    _profileApplyPending = false;
                }
                if (applyLive && connection is not null)
                {
                    if (_pcSender is { Config: not null } pc && !ConfigurePcAudio(pc, config) ||
                        _pcMicSender is { Config: not null } pcMic && !ConfigurePcAudio(pcMic, config))
                        throw new InvalidOperationException("A local audio sender rejected the profile.");
                    QueuePresetProposal(connection, mic: false, config);
                    QueuePresetProposal(connection, mic: true, config);
                }
            }
            await reconciliation.ConfigureAwait(false);
            return new AudioSettingsApplyResult(saved, true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AudioSettingsApplyResult(saved, false, ex);
        }
    }, ct);

    public void SetMutePcSpeakersWhenStreaming(bool enabled)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _audioSettings = _audioSettings with { MutePcSpeakersWhenStreaming = enabled };
            _settingsDirty = true;
            Publish(s => s with { MutePcSpeakersWhenStreaming = enabled });
            _ = ReconcilePcSpeakerMute();
            PersistAudioLevelsLocked();
        }
    }

    private void OnPcSpeakerMuteChanged() => _ = ReconcilePcSpeakerMute();

    private Task ReconcilePcSpeakerMute()
    {
        lock (_sync)
        {
            if (_pcMuteController is null || _disposed)
                return Task.CompletedTask;
            _pcMuteReconcileRequested = true;
            if (_pcMuteReconciliation is null || _pcMuteReconciliation.IsCompleted)
                _pcMuteReconciliation = Task.Run(() => RunPcMuteReconciliation(_pcMuteController));
            return _pcMuteReconciliation;
        }
    }

    private void RunPcMuteReconciliation(PcSpeakerMuteController controller)
    {
        while (true)
        {
            lock (_sync)
            {
                if (_disposed || !_pcMuteReconcileRequested)
                {
                    _pcMuteReconciliation = null;
                    return;
                }
                _pcMuteReconcileRequested = false;
            }

            string? defaultRenderId = controller.GetDefaultRenderEndpointId();
            bool conflict, shouldMutePc;
            lock (_sync)
            {
                if (_disposed)
                    continue;
                bool stream2Active = _pcSender is not null;
                var endpoint = Volatile.Read(ref _endpoint);
                bool stream1UsingSameDefaultEndpoint = HasSpeakerMuteConflict(
                    _activeConnection?.Media.Receiving == true, _snapshot.LocalMuted, endpoint, defaultRenderId);
                bool muteRequested = _audioSettings.MutePcSpeakersWhenStreaming && stream2Active;
                conflict = muteRequested && stream1UsingSameDefaultEndpoint;
                shouldMutePc = muteRequested && !conflict;
            }

            // Use the same device ID that was checked for a conflict, even if Windows changes default mid-call.
            controller.SetDesiredMuted(shouldMutePc, defaultRenderId);
            bool muted = controller.IsMutedByController;
            var reason = controller.RestorePendingReason;
            lock (_sync)
                if (!_disposed)
                    Publish(s => s with
                    {
                        PcSourceMuteConflictsWithStream1 = conflict,
                        PcSpeakerMutedByMimiWire = muted,
                        PcSpeakerRestorePending = reason != PcSpeakerRestorePendingReason.None,
                        PcSpeakerRestorePendingReason = reason
                    });
        }
    }

    internal static bool HasSpeakerMuteConflict(bool receiving, bool localMuted, EndpointStatus output, string? defaultId) =>
        receiving && !localMuted && defaultId is not null && output.Endpoint is { } endpoint &&
            string.Equals(endpoint.EndpointId, defaultId, StringComparison.OrdinalIgnoreCase);

    public Task StartPcAudioAsync(CancellationToken ct = default) => StartPcAudioAsync(false, ct);

    public Task StartPcAudioAsync(bool syntheticTone, CancellationToken ct = default) =>
        StartPcSenderAsync(mic: false, syntheticTone, ct);

    public Task<IReadOnlyList<CaptureEndpoint>> EnumeratePcMicEndpointsAsync(CancellationToken ct = default) =>
        WasapiMicCapture.EnumerateEndpointsAsync(ct);

    public void SetPcMicEndpoint(string? endpointId)
    {
        if (endpointId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Publish(s => s with { SelectedPcMicEndpointId = endpointId });
        }
    }

    public Task StartPcMicAsync(CancellationToken ct = default) => StartPcMicAsync(false, ct);

    public Task StartPcMicAsync(bool syntheticTone, CancellationToken ct = default) =>
        StartPcSenderAsync(mic: true, syntheticTone, ct);

    private int _pcAudioStopEpoch;
    private int _pcMicStopEpoch;
    private Task _pcCaptureDone = Task.CompletedTask;
    private Task _pcMicCaptureDone = Task.CompletedTask;

    private ref PcAudioSender? PcSender(bool mic) => ref (mic ? ref _pcMicSender : ref _pcSender);

    private async Task StartPcSenderAsync(bool mic, bool syntheticTone, CancellationToken ct,
        Connection? expectedConnection = null, int? expectedStopEpoch = null)
    {
        PcAudioSender sender;
        bool startedHere = false;
        while (true)
        {
            Task stopping, captureDone;
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (expectedConnection is not null && !ReferenceEquals(_activeConnection, expectedConnection))
                    return;
                if (expectedStopEpoch is int stopEpoch && (mic ? _pcMicStopEpoch : _pcAudioStopEpoch) != stopEpoch)
                    return;
                Connection connection = RequireConnection();
                stopping = mic ? _pcMicStop : _pcStop;
                captureDone = mic ? _pcMicCaptureDone : _pcCaptureDone;
                if (stopping.IsCompleted && captureDone.IsCompleted)
                {
                    if (PcSender(mic) is not { } existing)
                    {
                        sender = PcSender(mic) = new PcAudioSender(connection, mic, syntheticTone,
                            _snapshot.SelectedPcMicEndpointId);
                        PublishPcFlow(mic, StreamFlowState.Starting);
                        if (!mic)
                            _ = ReconcilePcSpeakerMute();
                        sender.Initialization = InitializePcAudioAsync(sender);
                        startedHere = true;
                    }
                    else
                        sender = existing;
                    break;
                }
            }
            if (!stopping.IsCompleted)
                await stopping.WaitAsync(ct).ConfigureAwait(false);
            if (!captureDone.IsCompleted)
                await captureDone.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        try { await sender.Initialization.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && startedHere)
        {
            lock (_sync)
                if (ReferenceEquals(PcSender(mic), sender))
                    StopPcSenderLocked(mic, "user_stop");
            throw;
        }
    }

    private async Task InitializePcAudioAsync(PcAudioSender sender)
    {
        try
        {
            await sender.Capture.Started.ConfigureAwait(false);
            Task written;
            lock (_sync)
            {
                if (!ReferenceEquals(PcSender(sender.Mic), sender))
                    throw new OperationCanceledException();
                var connection = sender.Connection;
                var config = AudioPresets.ResolveForTransport(_audioSettings, connection.Kind);
                ref AudioStreamConfig? lastConfig = ref (sender.Mic ? ref connection.LastPcMicConfig : ref connection.LastPcConfig);
                if (lastConfig is { } last)
                    config = WithNextEpoch(config, last);
                sender.Encoder = new CoreEncoder(config.ToEncoder() with { StreamId = sender.StreamId });
                sender.Config = lastConfig = config;
                sender.ControlWritten = written = connection.SendJsonWritten(config.Control("stream_start", sender.StreamId));
                SendPcState(sender, "capturing_silent");
                sender.LastAudibleUs = MonotonicClock.NowUs;
                PublishPcConfig(sender, config);
            }
            await written.ConfigureAwait(false);
        }
        catch
        {
            lock (_sync)
                if (ReferenceEquals(PcSender(sender.Mic), sender))
                {
                    StopPcSenderLocked(sender.Mic, "error");
                    PublishPcFlow(sender.Mic, StreamFlowState.ErrorRecoverable);
                }
            throw;
        }
    }

    public Task StopPcAudioAsync()
    {
        lock (_sync)
        {
            _pcAudioStopEpoch++;
            return Task.WhenAll(StopPcAudioLocked("user_stop"), ReconcilePcSpeakerMute());
        }
    }

    public Task StopPcMicAsync()
    {
        lock (_sync)
        {
            _pcMicStopEpoch++;
            return StopPcMicLocked("user_stop");
        }
    }

    private Task StopPcAudioLocked(string? reason) => StopPcSenderLocked(mic: false, reason);

    private Task StopPcMicLocked(string? reason) => StopPcSenderLocked(mic: true, reason);

    private Task StopPcSenderLocked(bool mic, string? reason)
    {
        ref Task stopping = ref (mic ? ref _pcMicStop : ref _pcStop);
        if (PcSender(mic) is not { } sender)
            return stopping;
        PcSender(mic) = null;
        if (!mic)
            _ = ReconcilePcSpeakerMute();
        if (mic) _pcMicCaptureDone = sender.Capture.Completion;
        else _pcCaptureDone = sender.Capture.Completion;
        sender.Capture.Dispose();
        Publish(s => mic
            ? s with { PcMic = StreamFlowState.Off, PcMicConfig = null }
            : s with { PcSystem = StreamFlowState.Off, PcAudioConfig = null });
        return stopping = FinishPcStopAsync(sender, reason);
    }

    private async Task FinishPcStopAsync(PcAudioSender sender, string? reason)
    {
        Task captureStopped = sender.Capture.Completion.WaitAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Task? eos = null;
        try
        {
            if (reason == "user_stop" && sender.Config is { } config)
            {
                await sender.ControlWritten.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                lock (_sync)
                    if (sender.ControlWritten.IsCompletedSuccessfully && ReferenceEquals(_activeConnection, sender.Connection))
                    {
                        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var silence = sender.Samples.AsSpan(0, config.FrameMs * 96);
                        silence.Clear();
                        ulong deadline = MonotonicClock.NowUs + sender.Connection.Transport.MediaDeadlineUs;
                        if (QueuePcFrame(sender, silence, sender.NextTimestamp, deadline, 0x0c, written))
                            eos = written.Task;
                    }
            }
        }
        finally { sender.Encoder?.Dispose(); }
        if (eos is not null)
            await eos.WaitAsync(TimeSpan.FromMicroseconds(sender.Connection.Transport.MediaDeadlineUs + 10_000),
                CancellationToken.None)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Task? stopWritten = null;
        lock (_sync)
            if (reason is not null && sender.Config is not null && ReferenceEquals(_activeConnection, sender.Connection))
            {
                var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (sender.Connection.TrySendJson(new { v = 1, op = "stream_stop", stream_id = sender.StreamId, reason }, written))
                    stopWritten = written.Task;
                else
                    _connection?.Cancel();
            }
        if (stopWritten is not null)
            await stopWritten.WaitAsync(TimeSpan.FromMilliseconds(40), CancellationToken.None)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await captureStopped.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void PumpPcAudio(PcAudioSender? sender, Connection connection, ulong now)
    {
        if (sender is null || sender.Connection != connection || sender.Config is not { } config ||
            !sender.ControlWritten.IsCompletedSuccessfully)
            return;
        if (sender.Capture.Completion.IsFaulted)
        {
            StopPcSenderLocked(sender.Mic, "error");
            PublishPcFlow(sender.Mic, StreamFlowState.ErrorRecoverable,
                sender.Mic ? "Windows microphone capture stopped" : "Windows system audio capture stopped");
            return;
        }
        Span<float> stereo = sender.Samples.AsSpan(0, config.FrameMs * 96);
        int sent = 0;
        while (sent < 4 && sender.Capture.TryReadFrame(stereo, config.FrameMs, now,
            out ulong timestamp, out ulong deadline, out bool silent))
        {
            sent++;
            sender.NextTimestamp = timestamp + (ulong)config.FrameMs * 48;
            QueuePcFrame(sender, stereo, timestamp, deadline, silent ? (byte)4 : (byte)0);
            var next = DetectAudioFlow(Math.Max(sender.Capture.RmsL, sender.Capture.RmsR), now, ref sender.LastAudibleUs);
            if (next is { } flow && (sender.Mic ? _snapshot.PcMic : _snapshot.PcSystem) != flow)
            {
                SendPcState(sender, flow == StreamFlowState.ActiveAudible ? "active" : "capturing_silent");
                PublishPcFlow(sender.Mic, flow);
            }
        }
    }

    private static bool QueuePcFrame(PcAudioSender sender, ReadOnlySpan<float> stereo, ulong timestamp,
        ulong deadline, byte flags, TaskCompletionSource? written = null)
    {
        Connection connection = sender.Connection;
        long sequence = connection.Codec.Reserve(sender.StreamId);
        MwStatus status = sender.Encoder!.Encode(stereo, timestamp, (uint)sequence, sender.Payload, out var header);
        if (status != MwStatus.Ok)
            return false;
        header.Flags = (byte)((header.Flags & ~0x02) | flags | (sender.SyncPending ? 0x02 : 0));
        sender.SyncPending = false;
        byte[] wire = connection.Codec.Seal(header, sender.Payload.AsSpan(0, header.PayloadLen),
            connection.Transport.KeepaliveLink, sequence);
        connection.Transport.EnqueueMedia(wire, deadline, written);
        return true;
    }

    private bool ConfigurePcAudio(PcAudioSender sender, AudioStreamConfig requested)
    {
        var previous = sender.Config!;
        var next = WithNextEpoch(requested, previous);
        bool codecChanged = next.Codec != previous.Codec;
        if (next != previous)
        {
            if ((next with { BitrateKbps = previous.BitrateKbps }) == previous && next.Codec == "opus")
            {
                if (sender.Encoder!.UpdateBitrate((uint)next.BitrateKbps * 1000) != MwStatus.Ok)
                {
                    ReportConfigError(sender.Connection, sender.StreamId);
                    return false;
                }
            }
            else
            {
                var encoder = new CoreEncoder(next.ToEncoder() with { StreamId = sender.StreamId });
                sender.Encoder!.Dispose();
                sender.Encoder = encoder;
            }
        }
        sender.SyncPending |= codecChanged;
        sender.ControlWritten = sender.Connection.SendJsonWritten(next.Control("config_ack", sender.StreamId));
        sender.Config = next;
        if (sender.Mic)
            sender.Connection.LastPcMicConfig = next;
        else
            sender.Connection.LastPcConfig = next;
        PublishPcConfig(sender, next);
        return true;
    }

    private static AudioStreamConfig WithNextEpoch(AudioStreamConfig requested, AudioStreamConfig current) =>
        requested with { ConfigEpoch = unchecked((byte)(current.ConfigEpoch + (current.Codec == requested.Codec ? 0 : 1))) };

    private void PublishPcConfig(PcAudioSender sender, AudioStreamConfig config) =>
        Publish(s => sender.Mic ? s with { PcMicConfig = config } : s with { PcAudioConfig = config });

    private void PublishPcFlow(bool mic, StreamFlowState flow, string? status = null) =>
        Publish(s => mic
            ? s with { PcMic = flow, StatusMessage = status ?? s.StatusMessage }
            : s with { PcSystem = flow, StatusMessage = status ?? s.StatusMessage });

    private static void SendPcState(PcAudioSender sender, string state) =>
        sender.Connection.SendJson(new { v = 1, op = "stream_state", stream_id = sender.StreamId, state, detail = "" });

    private static void ReportConfigError(Connection connection, int streamId) => connection.SendJson(new
    {
        v = 1, op = "error", stream_id = streamId, recoverable = true, code = "unsupported_config",
        message = "The requested audio configuration is unsupported."
    });

    public async Task SetVirtualMicEndpointAsync(string? endpointId)
    {
        if (endpointId is not null && (string.IsNullOrWhiteSpace(endpointId) || endpointId == "default"))
            throw new ArgumentException("Select an explicit render endpoint ID.", nameof(endpointId));
        Task? selection;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _micEndpointId = endpointId;
            _micPump.Active = false;
            _micPump.ClearPeaks();
            if (endpointId is null && _activeConnection is { } connection && (connection.Mic.Requested || connection.Mic.Receiving))
                BlockMic(connection);
            if (_silentSink)
            {
                var virtualState = endpointId is null ? VirtualMicEndpointState.NotSelected :
                    _silentMicEndpointState?.Invoke(endpointId) ?? VirtualMicEndpointState.Ready;
                var state = virtualState == VirtualMicEndpointState.Ready ? OutputEndpointState.Ready : OutputEndpointState.EndpointMissing;
                Volatile.Write(ref _micEndpoint, new EndpointStatus(state, null, VirtualMicState: virtualState));
                PublishMicEndpointRecovery();
                if (_activeConnection is { } active && (active.Mic.Requested || active.Mic.Receiving))
                {
                    if (!MicReady())
                        BlockMic(active);
                    else if (active.Mic.Receiving)
                        _micPump.Active = true;
                }
                return;
            }
            if (endpointId is not null)
                _micRenderer ??= new WasapiRenderer(_micPump, status => Volatile.Write(ref _micEndpoint, status),
                    allowDefault: false, requireVirtualCable: true);
            Volatile.Write(ref _micEndpoint, new EndpointStatus(OutputEndpointState.EndpointMissing, null));
            selection = _micSelection = _micRenderer?.SelectAsync(endpointId);
        }
        if (selection is null)
            return;
        try { await selection.ConfigureAwait(false); }
        finally
        {
            lock (_sync)
                if (ReferenceEquals(_micSelection, selection))
                {
                    _micSelection = null;
                    PublishMicEndpointRecovery();
                    if (_activeConnection is { } connection && (connection.Mic.Requested || connection.Mic.Receiving))
                    {
                        if (!MicReady())
                            BlockMic(connection);
                        else if (connection.Mic.Receiving)
                            _micPump.Active = true;
                    }
                }
        }
    }

    public Task StartPhoneMicAsync(string micProcessing = "voice", CancellationToken ct = default)
    {
        if (micProcessing is not ("voice" or "raw"))
            throw new ArgumentException("Microphone processing must be voice or raw.", nameof(micProcessing));
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            var connection = RequireConnection();
            if (!MicReady())
            {
                Publish(s => s with { PhoneMic = StreamFlowState.ErrorActionRequired });
                throw new InvalidOperationException("Select an available Virtual Mic render endpoint first.");
            }
            if (!connection.Mic.Requested || _snapshot.PhoneMic == StreamFlowState.WaitingAuth)
            {
                connection.SendJson(new { v = 1, op = "stream_request", stream_id = 3,
                    enabled = true, mic_processing = micProcessing });
                connection.Mic.Requested = true;
                connection.Mic.OutputBlocked = false;
                Publish(s => s with { PhoneMic = StreamFlowState.Starting, PhoneMicProcessing = micProcessing });
            }
            return Task.CompletedTask;
        }
    }

    public Task StopAllStreamsAsync() =>
        Task.WhenAll(StopPhoneMediaAsync(), StopPcAudioAsync(), StopPhoneMicAsync(), StopPcMicAsync());

    internal Task ExecuteTrayStreamCommandAsync(TrayStreamCommand command, string micProcessing = "voice")
    {
        lock (_sync)
        {
            if (command.SessionId is null || _snapshot.SessionId != command.SessionId ||
                _activeConnection is not { } connection || _snapshot.LinkState is not (LinkState.Connected or LinkState.Degraded))
                return Task.CompletedTask;

            return (command.StreamIndex, command.Action) switch
            {
                (0, TrayStreamAction.Stop) when _snapshot.PhoneMedia != StreamFlowState.Off => StopPhoneMediaAsync(),
                (1, TrayStreamAction.Stop) => StopPhoneMicAsync(),
                (1, TrayStreamAction.Start) => StartPhoneMicAsync(micProcessing),
                (2, TrayStreamAction.Stop) => StopPcAudioAsync(),
                (3, TrayStreamAction.Stop) => StopPcMicAsync(),
                (2, TrayStreamAction.Start) => StartPcSenderAsync(false, false, default, connection, _pcAudioStopEpoch),
                (3, TrayStreamAction.Start) => StartPcSenderAsync(true, false, default, connection, _pcMicStopEpoch),
                _ => Task.CompletedTask
            };
        }
    }

    public Task StopPhoneMediaAsync()
    {
        lock (_sync)
        {
            if (_activeConnection is { } connection)
            {
                // The phone can have a capture intent before it has reported any S1 state.
                StopIncoming(connection.Media, _pump);
                if (!connection.TrySendJson(new { v = 1, op = "stream_stop", stream_id = 1, reason = "user_stop" }))
                    _connection?.Cancel();
            }
            Publish(s => s with { PhoneMedia = StreamFlowState.Off, PhoneMediaConfig = null,
                S1ConfigConfirmation = RemoteConfigConfirmation.NotRequired });
            return ReconcilePcSpeakerMute();
        }
    }

    public Task StopPhoneMicAsync()
    {
        lock (_sync)
        {
            if (_activeConnection is { } connection && (connection.Mic.Requested || connection.Mic.Receiving))
            {
                bool requested = connection.Mic.Requested;
                StopIncoming(connection.Mic, _micPump);
                connection.Mic.Requested = false;
                connection.Mic.OutputBlocked = true;
                bool sent = requested
                    ? connection.TrySendJson(new { v = 1, op = "stream_request", stream_id = 3, enabled = false, mic_processing = "voice" })
                    : connection.TrySendJson(new { v = 1, op = "stream_stop", stream_id = 3, reason = "user_stop" });
                if (!sent)
                    _connection?.Cancel();
            }
            Publish(s => s with { PhoneMic = StreamFlowState.Off, PhoneMicConfig = null, PhoneMicProcessing = null,
                S3ConfigConfirmation = RemoteConfigConfirmation.NotRequired });
            return Task.CompletedTask;
        }
    }

    public void SetMicMuted(bool muted)
    {
        lock (_sync)
        {
            _micPump.Muted = muted;
            Publish(s => s with { MicMuted = muted });
        }
    }

    public void SetMicVolume(float gain, bool persist = false) => SetReceiverVolume(gain, persist, mic: true);

    private void SetReceiverVolume(float gain, bool persist, bool mic)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 4)
            throw new ArgumentOutOfRangeException(nameof(gain));
        var pump = mic ? _micPump : _pump;
        pump.Gain = gain;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Match the last settings update if concurrent callers wrote the lock-free gain out of order.
            pump.Gain = gain;
            float storedGain = Math.Clamp(gain, 0f, 2f);
            _audioSettings = mic ? _audioSettings with { PhoneMicVolume = storedGain }
                : _audioSettings with { PhoneMediaVolume = storedGain };
            _settingsDirty = true;
            _snapshot = mic ? _snapshot with { MicVolume = gain } : _snapshot with { LocalVolume = gain };
            if (persist)
                PersistAudioLevelsLocked();
        }
    }

    public void PersistAudioLevels()
    {
        lock (_sync)
            PersistAudioLevelsLocked();
    }

    private void PersistAudioLevelsLocked()
    {
        if (!_settingsDirty)
            return;
        if (!_settingsStore.IsEphemeral)
            _settingsStore.Save(_audioSettings);
        _settingsDirty = false;
    }

    private Connection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _activeConnection ?? throw new InvalidOperationException("Connect to a paired phone first.");
    }

    private bool MicReady()
    {
        EndpointStatus endpoint = Volatile.Read(ref _micEndpoint);
        return GetVirtualMicState(endpoint) == VirtualMicEndpointState.Ready;
    }

    private VirtualMicEndpointState GetVirtualMicState(EndpointStatus endpoint) => _micEndpointId is null
        ? VirtualMicEndpointState.NotSelected
        : _micSelection is not null || endpoint.VirtualMicState == VirtualMicEndpointState.NotSelected ||
            endpoint.VirtualMicState == VirtualMicEndpointState.Ready && !_silentSink &&
            !string.Equals(endpoint.Endpoint?.EndpointId, _micEndpointId, StringComparison.OrdinalIgnoreCase)
            ? VirtualMicEndpointState.Disconnected : endpoint.VirtualMicState;

    // The caller holds _sync. Recovery only clears the error; a new user request starts capture.
    private void PublishMicEndpointRecovery()
    {
        if (_snapshot.PhoneMic == StreamFlowState.ErrorActionRequired && MicReady())
            Publish(s => s with { PhoneMic = StreamFlowState.Off });
    }

    private void BlockMic(Connection connection)
    {
        bool active = connection.Mic.Requested || connection.Mic.Receiving;
        StopIncoming(connection.Mic, _micPump);
        connection.Mic.Requested = false;
        if (active && !connection.Mic.OutputBlocked)
        {
            connection.Mic.OutputBlocked = true;
            if (!connection.TrySendJson(new { v = 1, op = "stream_stop", stream_id = 3, reason = "endpoint_lost" }))
                _connection?.Cancel();
        }
        Publish(s => s with { PhoneMic = StreamFlowState.ErrorActionRequired, PhoneMicConfig = null,
            S3ConfigConfirmation = RemoteConfigConfirmation.NotRequired });
    }

    private static StreamFlowState? DetectAudioFlow(float rms, ulong now, ref ulong lastAudible)
    {
        if (rms >= 0.0002511886f)
        {
            lastAudible = now;
            return StreamFlowState.ActiveAudible;
        }
        return now - lastAudible >= 2_000_000 ? StreamFlowState.ActiveSilent : null;
    }
}
