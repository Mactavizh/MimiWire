using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public sealed partial class MimiWireClientSession
{
    private Connection? _activeConnection;
    private PcAudioSender? _pcSender;
    private Task _pcStop = Task.CompletedTask;
    private string? _micEndpointId;
    private WasapiRenderer? _micRenderer;
    private Task? _micSelection;
    private EndpointStatus _micEndpoint = new(OutputEndpointState.EndpointMissing, null);

    private sealed class PcAudioSender(Connection connection, bool syntheticTone)
    {
        internal readonly Connection Connection = connection;
        internal readonly WasapiLoopbackCapture Capture = new(syntheticTone);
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
        internal AudioStreamConfig? PendingPresetProposal;
        internal bool Receiving;
        internal bool Requested;
        internal bool OutputBlocked;
        internal ulong LastAudibleUs;
    }

    public AudioSettings GetAudioSettings()
    {
        lock (_sync) return _audioSettings;
    }

    public Task ApplyAudioSettingsAsync(AudioSettings settings, CancellationToken ct = default) => Task.Run(() =>
    {
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var connection = _activeConnection;
            var config = AudioPresets.Resolve(settings, connection?.Kind ?? TransportKind.LanUdp);
            _settingsStore.Save(settings);
            var receiver = AudioPresets.Receiver(settings, connection?.Kind);
            if (_receiver.UpdateConfig(receiver) != MwStatus.Ok || _micReceiver.UpdateConfig(receiver) != MwStatus.Ok)
                throw new ArgumentException("The audio receiver rejected this profile.", nameof(settings));
            _audioSettings = settings;
            Publish(s => s with { ActivePresetId = settings.ActivePreset });
            if (connection is null)
                return;
            if (_pcSender is { Config: not null } pc)
                ConfigurePcAudio(pc, config);
            if (connection.Media.Receiving)
            {
                connection.Media.PendingPresetProposal = null;
                connection.SendJson(config.Control("config_propose", 1));
            }
            if (connection.Mic.Receiving)
            {
                connection.Mic.PendingPresetProposal = null;
                connection.SendJson(config.Control("config_propose", 3));
            }
        }
    }, ct);

    public Task StartPcAudioAsync(CancellationToken ct = default) => StartPcAudioAsync(false, ct);

    public async Task StartPcAudioAsync(bool syntheticTone, CancellationToken ct = default)
    {
        PcAudioSender sender;
        bool startedHere = false;
        while (true)
        {
            Task stopping;
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                Connection connection = RequireConnection();
                stopping = _pcStop;
                if (stopping.IsCompleted)
                {
                    if (_pcSender is null)
                    {
                        sender = _pcSender = new PcAudioSender(connection, syntheticTone);
                        Publish(s => s with { PcSystem = StreamFlowState.Starting });
                        sender.Initialization = InitializePcAudioAsync(sender);
                        startedHere = true;
                    }
                    else
                        sender = _pcSender;
                    break;
                }
            }
            await stopping.WaitAsync(ct).ConfigureAwait(false);
        }
        try { await sender.Initialization.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && startedHere)
        {
            lock (_sync)
                if (ReferenceEquals(_pcSender, sender))
                    StopPcAudioLocked("user_stop");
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
                if (!ReferenceEquals(_pcSender, sender))
                    throw new OperationCanceledException();
                var connection = sender.Connection;
                var config = AudioPresets.ResolveForTransport(_audioSettings, connection.Kind);
                if (connection.LastPcConfig is { } last)
                    config = WithNextEpoch(config, last);
                sender.Encoder = new CoreEncoder(config.ToEncoder());
                sender.Config = connection.LastPcConfig = config;
                sender.ControlWritten = written = connection.SendJsonWritten(config.Control("stream_start", 2));
                SendPcState(connection, "capturing_silent");
                sender.LastAudibleUs = MonotonicClock.NowUs;
                Publish(s => s with { PcAudioConfig = config });
            }
            await written.ConfigureAwait(false);
        }
        catch
        {
            lock (_sync)
                if (ReferenceEquals(_pcSender, sender))
                {
                    StopPcAudioLocked("error");
                    Publish(s => s with { PcSystem = StreamFlowState.ErrorRecoverable });
                }
            throw;
        }
    }

    public Task StopPcAudioAsync()
    {
        lock (_sync) return StopPcAudioLocked("user_stop");
    }

    private Task StopPcAudioLocked(string? reason)
    {
        if (_pcSender is not { } sender)
            return _pcStop;
        _pcSender = null;
        sender.Capture.Dispose();
        Task? eos = null;
        if (reason == "user_stop" && sender.Config is { } config && sender.ControlWritten.IsCompletedSuccessfully)
        {
            var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var silence = sender.Samples.AsSpan(0, config.FrameMs * 96);
            silence.Clear();
            ulong deadline = MonotonicClock.NowUs + sender.Connection.Transport.MediaDeadlineUs;
            if (QueuePcFrame(sender, silence, sender.NextTimestamp, deadline, 0x0c, written))
                eos = written.Task;
        }
        sender.Encoder?.Dispose();
        Publish(s => s with { PcSystem = StreamFlowState.Off, PcAudioConfig = null });
        return _pcStop = FinishPcStopAsync(sender, reason, eos);
    }

    private async Task FinishPcStopAsync(PcAudioSender sender, string? reason, Task? eos)
    {
        if (eos is not null)
            await eos.WaitAsync(TimeSpan.FromMicroseconds(sender.Connection.Transport.MediaDeadlineUs + 10_000),
                CancellationToken.None)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_sync)
            if (reason is not null && sender.Config is not null && ReferenceEquals(_activeConnection, sender.Connection))
                sender.Connection.TrySendJson(new { v = 1, op = "stream_stop", stream_id = 2, reason });
        await sender.Capture.Completion.WaitAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void PumpPcAudio(Connection connection, ulong now)
    {
        if (_pcSender is not { } sender || sender.Connection != connection || sender.Config is not { } config ||
            !sender.ControlWritten.IsCompletedSuccessfully)
            return;
        if (sender.Capture.Completion.IsFaulted)
        {
            StopPcAudioLocked("error");
            Publish(s => s with { PcSystem = StreamFlowState.ErrorRecoverable,
                StatusMessage = "Windows system audio capture stopped" });
            return;
        }
        Span<float> stereo = sender.Samples.AsSpan(0, config.FrameMs * 96);
        int sent = 0;
        while (sent < 4 && sender.Capture.TryReadFrame(stereo, config.FrameMs, now, connection.Transport.MediaDeadlineUs,
            out ulong timestamp, out ulong deadline, out bool silent))
        {
            sent++;
            sender.NextTimestamp = timestamp + (ulong)config.FrameMs * 48;
            QueuePcFrame(sender, stereo, timestamp, deadline, silent ? (byte)4 : (byte)0);
            var next = DetectAudioFlow(Math.Max(sender.Capture.RmsL, sender.Capture.RmsR), now, ref sender.LastAudibleUs);
            if (next is { } flow && _snapshot.PcSystem != flow)
            {
                SendPcState(connection, flow == StreamFlowState.ActiveAudible ? "active" : "capturing_silent");
                Publish(s => s with { PcSystem = flow });
            }
        }
    }

    private static bool QueuePcFrame(PcAudioSender sender, ReadOnlySpan<float> stereo, ulong timestamp,
        ulong deadline, byte flags, TaskCompletionSource? written = null)
    {
        Connection connection = sender.Connection;
        long sequence = connection.Codec.Reserve(2);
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

    private void ConfigurePcAudio(PcAudioSender sender, AudioStreamConfig requested)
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
                    ReportConfigError(sender.Connection, 2);
                    return;
                }
            }
            else
            {
                var encoder = new CoreEncoder(next.ToEncoder());
                sender.Encoder!.Dispose();
                sender.Encoder = encoder;
            }
        }
        sender.SyncPending |= codecChanged;
        sender.ControlWritten = sender.Connection.SendJsonWritten(next.Control("config_ack", 2));
        sender.Config = sender.Connection.LastPcConfig = next;
        Publish(s => s with { PcAudioConfig = next });
    }

    private static AudioStreamConfig WithNextEpoch(AudioStreamConfig requested, AudioStreamConfig current) =>
        requested with { ConfigEpoch = unchecked((byte)(current.ConfigEpoch + (current.Codec == requested.Codec ? 0 : 1))) };

    private static void SendPcState(Connection connection, string state) =>
        connection.SendJson(new { v = 1, op = "stream_state", stream_id = 2, state, detail = "" });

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
                var state = endpointId is null ? OutputEndpointState.EndpointMissing : OutputEndpointState.Ready;
                Volatile.Write(ref _micEndpoint, new EndpointStatus(state, null));
                PublishMicEndpointRecovery();
                if (endpointId is not null && _activeConnection?.Mic.Receiving == true)
                    _micPump.Active = true;
                return;
            }
            if (endpointId is not null)
                _micRenderer ??= new WasapiRenderer(_micPump, status => Volatile.Write(ref _micEndpoint, status),
                    allowDefault: false);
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
                Publish(s => s with { PhoneMic = StreamFlowState.Starting });
            }
            return Task.CompletedTask;
        }
    }

    public Task StopPhoneMediaAsync()
    {
        lock (_sync)
        {
            if (_activeConnection is { } connection && connection.Media.Receiving)
            {
                StopIncoming(connection.Media, _pump);
                if (!connection.TrySendJson(new { v = 1, op = "stream_stop", stream_id = 1, reason = "user_stop" }))
                    _connection?.Cancel();
            }
            Publish(s => s with { PhoneMedia = StreamFlowState.Off, PhoneMediaConfig = null });
            return Task.CompletedTask;
        }
    }

    public Task StopPhoneMicAsync()
    {
        lock (_sync)
        {
            if (_activeConnection is { } connection && (connection.Mic.Requested || connection.Mic.Receiving))
            {
                StopIncoming(connection.Mic, _micPump);
                connection.Mic.Requested = false;
                if (!connection.TrySendJson(new { v = 1, op = "stream_request", stream_id = 3, enabled = false, mic_processing = "voice" }))
                    _connection?.Cancel();
            }
            Publish(s => s with { PhoneMic = StreamFlowState.Off, PhoneMicConfig = null });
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

    public void SetMicVolume(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 4)
            throw new ArgumentOutOfRangeException(nameof(gain));
        _micPump.Gain = gain;
    }

    private Connection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _activeConnection ?? throw new InvalidOperationException("Connect to a paired phone first.");
    }

    private bool MicReady()
    {
        EndpointStatus endpoint = Volatile.Read(ref _micEndpoint);
        return endpoint.State == OutputEndpointState.Ready && (_silentSink ||
            _micSelection is null && _micEndpointId is not null &&
            string.Equals(endpoint.Endpoint?.EndpointId, _micEndpointId, StringComparison.OrdinalIgnoreCase));
    }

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
        Publish(s => s with { PhoneMic = StreamFlowState.ErrorActionRequired, PhoneMicConfig = null });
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
