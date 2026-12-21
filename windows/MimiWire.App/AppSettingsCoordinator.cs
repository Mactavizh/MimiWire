using MimiWire.Core.Config;
using MimiWire.Core.Session;

namespace MimiWire.App;

internal sealed record CustomAudioProfilePatch(string? Codec = null, string? OpusApp = null, int? FrameMs = null,
    int? BitrateKbps = null, int? RedDepthUdp = null, string? BufferMode = null, int? TargetBufMs = null,
    int? MaxBufMs = null, float? GainDb = null, bool? LimiterEnabled = null)
{
    internal CustomAudioProfile Apply(CustomAudioProfile current) => current with
    {
        Codec = Codec ?? current.Codec,
        OpusApp = OpusApp ?? current.OpusApp,
        FrameMs = FrameMs ?? current.FrameMs,
        BitrateKbps = BitrateKbps ?? current.BitrateKbps,
        RedDepthUdp = RedDepthUdp ?? current.RedDepthUdp,
        BufferMode = BufferMode ?? current.BufferMode,
        TargetBufMs = TargetBufMs ?? current.TargetBufMs,
        MaxBufMs = MaxBufMs ?? current.MaxBufMs,
        GainDb = GainDb ?? current.GainDb,
        LimiterEnabled = LimiterEnabled ?? current.LimiterEnabled
    };
}

internal sealed record AppSettingsPatch(string? ActivePreset = null, CustomAudioProfilePatch? Custom = null,
    float? PhoneMediaVolume = null, float? PhoneMicVolume = null, bool? MutePcSpeakersWhenStreaming = null,
    ThemeMode? ThemeMode = null, AccentMode? AccentMode = null, bool? ShowBrandDecoration = null,
    CloseBehavior? CloseBehavior = null, ExplicitOutputDisconnectBehavior? ExplicitOutputDisconnectBehavior = null,
    DarkContrastMode? DarkContrastMode = null, WindowBackdropMode? WindowBackdropMode = null, MotionStyle? MotionStyle = null,
    CardCornerRadiusMode? CardCornerRadiusMode = null, bool? OnboardingCompleted = null)
{
    internal bool ChangesAppearance => ThemeMode is not null || AccentMode is not null || ShowBrandDecoration is not null ||
        DarkContrastMode is not null || WindowBackdropMode is not null || MotionStyle is not null || CardCornerRadiusMode is not null;

    internal AudioSettings Apply(AudioSettings current) => current with
    {
        ActivePreset = ActivePreset ?? current.ActivePreset,
        Custom = Custom?.Apply(current.Custom) ?? current.Custom,
        PhoneMediaVolume = PhoneMediaVolume ?? current.PhoneMediaVolume,
        PhoneMicVolume = PhoneMicVolume ?? current.PhoneMicVolume,
        MutePcSpeakersWhenStreaming = MutePcSpeakersWhenStreaming ?? current.MutePcSpeakersWhenStreaming,
        ThemeMode = ThemeMode ?? current.ThemeMode,
        AccentMode = AccentMode ?? current.AccentMode,
        DarkContrastMode = DarkContrastMode ?? current.DarkContrastMode,
        WindowBackdropMode = WindowBackdropMode ?? current.WindowBackdropMode,
        MotionStyle = MotionStyle ?? current.MotionStyle,
        CardCornerRadiusMode = CardCornerRadiusMode ?? current.CardCornerRadiusMode,
        ShowBrandDecoration = ShowBrandDecoration ?? current.ShowBrandDecoration,
        CloseBehavior = CloseBehavior ?? current.CloseBehavior,
        OnboardingCompleted = OnboardingCompleted ?? current.OnboardingCompleted,
        ExplicitOutputDisconnectBehavior = ExplicitOutputDisconnectBehavior ?? current.ExplicitOutputDisconnectBehavior
    };
}

internal readonly record struct AppSettingsState(long Revision, AudioSettings Settings);
internal enum AppSettingsSubmission { Accepted, StaleRevision, Invalid }
internal readonly record struct AppSettingsCommitResult(long Revision, AppSettingsSubmission Submission,
    bool Saved, bool AppliedLocally, RemoteConfigConfirmation S1Confirmation, RemoteConfigConfirmation S3Confirmation,
    Exception? Error);

internal sealed class AppSettingsCoordinator : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Func<AudioSettings, bool, long?, Task<AudioSettingsApplyResult>> _apply;
    private readonly Func<long?> _activeConnectionId;
    private readonly Func<(RemoteConfigConfirmation S1, RemoteConfigConfirmation S3)> _confirmations;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly List<TaskCompletionSource<AppSettingsCommitResult>> _pending = [];
    private AppSettingsState _desired;
    private AudioSettings _saved;
    private Task<AppSettingsCommitResult>? _latest;
    private bool _writing, _due, _disposed;
    private (bool Selected, long? ConnectionId) _preset;
    private long _lastDebouncedEdit;
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(250);

    internal AppSettingsCoordinator(MimiWireClientSession session, TimeProvider? timeProvider = null)
        : this(session.GetAudioSettings(), (settings, reapply, target) =>
            session.ApplySettingsCoreAsync(settings, reapply, target, default), () => session.ActiveConnectionId, () =>
        {
            var snapshot = session.GetSnapshot();
            return (snapshot.S1ConfigConfirmation, snapshot.S3ConfigConfirmation);
        }, timeProvider)
    { }

    internal AppSettingsCoordinator(AudioSettings initial, Func<AudioSettings, Task<AudioSettingsApplyResult>> apply,
        Func<(RemoteConfigConfirmation S1, RemoteConfigConfirmation S3)> confirmations, TimeProvider? timeProvider = null)
        : this(initial, (settings, _, _) => apply(settings), () => null, confirmations, timeProvider)
    { }

    private AppSettingsCoordinator(AudioSettings initial, Func<AudioSettings, bool, long?, Task<AudioSettingsApplyResult>> apply,
        Func<long?> activeConnectionId, Func<(RemoteConfigConfirmation S1, RemoteConfigConfirmation S3)> confirmations,
        TimeProvider? timeProvider)
    {
        _desired = new(0, initial);
        _saved = initial;
        _apply = apply;
        _activeConnectionId = activeConnectionId;
        _confirmations = confirmations;
        _clock = timeProvider ?? TimeProvider.System;
        _timer = _clock.CreateTimer(_ => OnDebounceElapsed(),
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal AppSettingsState GetState()
    {
        lock (_gate) return _desired;
    }

    internal Task<AppSettingsCommitResult> SubmitAsync(AppSettingsPatch patch, long? expectedRevision = null, bool debounce = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (expectedRevision is long revision && revision != _desired.Revision)
                return Task.FromResult(new AppSettingsCommitResult(_desired.Revision, AppSettingsSubmission.StaleRevision,
                    false, false, default, default, null));
            var next = patch.Apply(_desired.Settings);
            try
            {
                if (patch.Custom?.GainDb is < -12 or > 12)
                    throw new ArgumentOutOfRangeException(nameof(patch), "Software gain must be between -12 and 12 dB.");
                AudioPresets.Validate(next);
            }
            catch (ArgumentException ex)
            {
                return Task.FromResult(new AppSettingsCommitResult(_desired.Revision, AppSettingsSubmission.Invalid,
                    false, false, default, default, ex));
            }
            // Coalescing unrelated or receiver-only edits must not trigger remote negotiation or retarget an earlier preset.
            if (patch.ActivePreset is not null ||
                next.ActivePreset == "custom" && !next.Custom.HasSameEncoding(_desired.Settings.Custom))
                _preset = (true, _activeConnectionId());
            _desired = new(_desired.Revision + 1, next);
            var completion = new TaskCompletionSource<AppSettingsCommitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Add(completion);
            var task = _latest = completion.Task;
            if (debounce && !_due)
            {
                _lastDebouncedEdit = _clock.GetTimestamp();
                _timer.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
            }
            else
                MakeDue();
            return task;
        }
    }

    private void OnDebounceElapsed()
    {
        lock (_gate)
        {
            if (_disposed || _pending.Count == 0 || _due)
                return;
            var remaining = DebounceDelay - _clock.GetElapsedTime(_lastDebouncedEdit);
            if (remaining > TimeSpan.Zero)
                _timer.Change(remaining, Timeout.InfiniteTimeSpan);
            else
                MakeDue();
        }
    }

    internal Task<AppSettingsCommitResult>? FlushAsync()
    {
        lock (_gate)
        {
            MakeDue();
            return _latest;
        }
    }

    private void MakeDue()
    {
        lock (_gate)
        {
            if (_pending.Count == 0)
                return;
            _due = true;
            if (_writing)
                return;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _due = false;
            _writing = true;
            var state = _desired;
            var preset = _preset;
            _preset = default;
            var batch = _pending.ToArray();
            _pending.Clear();
            _ = Task.Run(() => CommitAsync(state, batch, preset));
        }
    }

    private async Task CommitAsync(AppSettingsState state, TaskCompletionSource<AppSettingsCommitResult>[] batch,
        (bool Selected, long? ConnectionId) preset)
    {
        AudioSettingsApplyResult applied;
        try { applied = await _apply(state.Settings, preset.Selected, preset.ConnectionId).ConfigureAwait(false); }
        catch (Exception ex) { applied = new(false, false, ex); }
        (RemoteConfigConfirmation S1, RemoteConfigConfirmation S3) confirmations;
        try { confirmations = _confirmations(); }
        catch (Exception ex)
        {
            confirmations = default;
            applied = applied with { Error = applied.Error ?? ex };
        }
        var result = new AppSettingsCommitResult(state.Revision, AppSettingsSubmission.Accepted, applied.Saved,
            applied.AppliedLocally, confirmations.S1, confirmations.S3, applied.Error);
        lock (_gate)
        {
            if (applied.Saved)
                _saved = state.Settings;
            else if (_desired.Revision == state.Revision)
                _desired = new(state.Revision + 1, _saved);
            _writing = false;
            foreach (var completion in batch)
                completion.SetResult(result);
            if (_due)
                MakeDue();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<AppSettingsCommitResult>? final;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            final = FlushAsync();
        }
        if (final is not null)
            await final.ConfigureAwait(false);
        await _timer.DisposeAsync().ConfigureAwait(false);
    }
}
