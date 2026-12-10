using System.Text.Json;
using System.Text.Json.Serialization;

namespace MimiWire.Core.Audio;

public enum PcSpeakerRestorePendingReason { None, UnmuteFailed, JournalCleanupFailed }

internal interface IEndpointMuteBackend : IDisposable
{
    bool IsReady => true;
    string? GetDefaultMultimediaRenderEndpointId();
    bool TryGetMute(string endpointId, out bool muted);
    bool TrySetMute(string endpointId, bool muted);
    event Action? DefaultRenderEndpointChanged;
    event Action? EndpointsChanged { add { } remove { } }
}

internal sealed class PcSpeakerMuteController : IDisposable
{
    private sealed record PendingMute(
        [property: JsonPropertyName("endpoint_id")] string? EndpointId,
        [property: JsonPropertyName("cleared")] bool Cleared = false);

    private readonly object _gate = new();
    private readonly IEndpointMuteBackend _backend;
    private readonly string _pendingPath;
    private readonly string _lockPath;
    private readonly bool _ephemeral;
    private FileStream? _journalLock;
    private bool _ownsJournal;
    private bool _desiredMute;
    private bool _disposed;
    private bool _journalRecoveryPending;
    private bool _restoreFailed;
    private bool _cleanupPending;
    private string? _mutedEndpointId;
    private string? _restoreEndpointId;

    internal PcSpeakerMuteController(IEndpointMuteBackend backend, string? pendingPath = null, bool ephemeral = false)
    {
        _pendingPath = Path.GetFullPath(pendingPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "pending_pc_mute.json"));
        _lockPath = _pendingPath + ".lock";
        _backend = backend;
        _ephemeral = ephemeral;
        if (_ephemeral)
        {
            _ownsJournal = true;
        }
        else
        {
            _ownsJournal = TryAcquireJournalLockLocked();
            if (_ownsJournal)
                ReconcilePendingMute();
        }
        _backend.DefaultRenderEndpointChanged += OnDefaultRenderEndpointChanged;
        _backend.EndpointsChanged += OnEndpointsChanged;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    internal event Action? StateChanged;

    // The session can take over default-device reconciliation to check Stream 1 before migrating the mute.
    internal event Action? DefaultRenderEndpointChanged;

    internal bool IsMutedByController => MutedEndpointId is not null;

    internal bool IsRestorePending => RestorePendingReason != PcSpeakerRestorePendingReason.None;

    internal PcSpeakerRestorePendingReason RestorePendingReason
    {
        get { lock (_gate) return PendingReasonLocked; }
    }

    private PcSpeakerRestorePendingReason PendingReasonLocked => _restoreFailed ? PcSpeakerRestorePendingReason.UnmuteFailed :
        _journalRecoveryPending || _cleanupPending ? PcSpeakerRestorePendingReason.JournalCleanupFailed :
        PcSpeakerRestorePendingReason.None;

    internal bool OwnsJournal
    {
        get { lock (_gate) return _ownsJournal; }
    }

    internal string? MutedEndpointId
    {
        get { lock (_gate) return _mutedEndpointId; }
    }

    internal string? GetDefaultRenderEndpointId()
    {
        lock (_gate)
            return _disposed ? null : _backend.GetDefaultMultimediaRenderEndpointId();
    }

    private bool TryAcquireJournalLockLocked()
    {
        if (_journalLock is not null)
            return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
            _journalLock = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool EnsureJournalOwnershipLocked()
    {
        if (_ownsJournal)
            return true;
        if (!TryAcquireJournalLockLocked())
            return false;
        _ownsJournal = true;
        ReconcilePendingMute();
        return true;
    }

    private void ReconcilePendingMute()
    {
        if (_ephemeral || !_ownsJournal)
            return;
        PendingMute? pending;
        try
        {
            pending = JsonSerializer.Deserialize<PendingMute>(File.ReadAllBytes(_pendingPath));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _journalRecoveryPending = false;
            _cleanupPending = false;
            return;
        }
        catch (JsonException)
        {
            _journalRecoveryPending = false;
            ClearPendingJournal();
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep recovery pending so a later mute can never overwrite an unread journal for another endpoint.
            _journalRecoveryPending = true;
            return;
        }
        _journalRecoveryPending = false;
        if (pending is null || pending.Cleared || string.IsNullOrWhiteSpace(pending.EndpointId))
        {
            ClearPendingJournal();
            return;
        }
        string id = pending.EndpointId;
        if (_backend.TryGetMute(id, out bool isMuted) && !isMuted)
        {
            ClearPendingJournal();
            return;
        }
        if (_backend.TrySetMute(id, false))
        {
            ClearPendingJournal();
            return;
        }
        // Keep the unresolved endpoint ID and journal file so device arrival or next launch retries restoration.
        _restoreEndpointId = _mutedEndpointId = id;
        _restoreFailed = true;
    }

    internal void SetDesiredMuted(bool desiredMute) => SetDesiredMuted(desiredMute, resolveDefault: true, defaultId: null);

    internal void SetDesiredMuted(bool desiredMute, string? defaultId) =>
        SetDesiredMuted(desiredMute, resolveDefault: false, defaultId);

    private void SetDesiredMuted(bool desiredMute, bool resolveDefault, string? defaultId)
    {
        bool changed;
        lock (_gate)
        {
            if (_disposed)
                return;
            _desiredMute = desiredMute;
            string? previousMuted = _mutedEndpointId;
            var previousPending = PendingReasonLocked;
            if (!EnsureJournalOwnershipLocked())
                return;
            if (desiredMute && resolveDefault)
                defaultId = _backend.GetDefaultMultimediaRenderEndpointId();
            ApplyMute(desiredMute ? defaultId : null);
            changed = !string.Equals(previousMuted, _mutedEndpointId, StringComparison.OrdinalIgnoreCase) ||
                previousPending != PendingReasonLocked;
        }
        if (changed)
            StateChanged?.Invoke();
    }

    private void ApplyMute(string? defaultId)
    {
        if (_journalRecoveryPending)
        {
            ReconcilePendingMute();
            if (_journalRecoveryPending)
                return;
        }
        if (_cleanupPending)
        {
            ClearPendingJournal();
            if (_cleanupPending)
                return;
        }
        if (_mutedEndpointId is not null && string.Equals(_mutedEndpointId, defaultId, StringComparison.OrdinalIgnoreCase) && !_restoreFailed)
            return;
        if (!RestoreEndpoint())
            return;
        if (defaultId is null || !_ownsJournal || !_backend.IsReady || _cleanupPending)
            return;
        if (!_backend.TryGetMute(defaultId, out bool alreadyMuted) || alreadyMuted || !TryWritePending(defaultId))
            return;
        if (_backend.TrySetMute(defaultId, true))
        {
            _restoreEndpointId = _mutedEndpointId = defaultId;
            _restoreFailed = false;
        }
        else
            ClearPendingJournal();
    }

    private bool RestoreEndpoint()
    {
        if (_restoreEndpointId is not { } id)
        {
            _mutedEndpointId = null;
            _restoreFailed = false;
            return true;
        }
        // Never discard an unresolved restore even if the endpoint is temporarily unplugged or audio service restarted.
        if (!_backend.TrySetMute(id, false))
        {
            _mutedEndpointId = id;
            _restoreFailed = true;
            return false;
        }
        _restoreEndpointId = null;
        _mutedEndpointId = null;
        _restoreFailed = false;
        ClearPendingJournal();
        return true;
    }

    private bool TryWritePending(string endpointId) => TryWritePendingRecord(new PendingMute(endpointId, Cleared: false));

    private bool TryWritePendingRecord(PendingMute record)
    {
        if (_ephemeral)
            return true;
        string temp = _pendingPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath)!);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, record);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, _pendingPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally { TryDelete(temp); }
    }

    private void ClearPendingJournal()
    {
        if (_ephemeral)
        {
            _cleanupPending = false;
            return;
        }
        if (TryDelete(_pendingPath))
        {
            _cleanupPending = false;
            return;
        }
        // If deletion fails (e.g., transient lock), write an explicit cleared tombstone (atomic move, then in-place fallback)
        // so a restart never replays a stale restore.
        var tombstone = new PendingMute(null, Cleared: true);
        if (TryWritePendingRecord(tombstone) || TryOverwriteInPlace(tombstone))
            _cleanupPending = false;
        else
            _cleanupPending = true;
    }

    private bool TryOverwriteInPlace(PendingMute record)
    {
        try
        {
            using var file = new FileStream(_pendingPath, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite);
            JsonSerializer.Serialize(file, record);
            file.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void OnDefaultRenderEndpointChanged() => ThreadPool.QueueUserWorkItem(_ =>
    {
        if (DefaultRenderEndpointChanged is { } reconcile)
        {
            reconcile();
            return;
        }
        ReconcileFromEvent();
    });

    private void OnEndpointsChanged() => ThreadPool.QueueUserWorkItem(_ =>
    {
        bool hadPending;
        lock (_gate)
            hadPending = !_disposed && (_restoreEndpointId is not null || _journalRecoveryPending || _cleanupPending);
        if (!hadPending)
            return;
        if (DefaultRenderEndpointChanged is { } reconcile)
        {
            reconcile();
            return;
        }
        ReconcileFromEvent();
    });

    private void ReconcileFromEvent()
    {
        bool changed;
        lock (_gate)
        {
            if (_disposed || (!_desiredMute && _restoreEndpointId is null && !_journalRecoveryPending && !_cleanupPending))
                return;
            if (!EnsureJournalOwnershipLocked())
                return;
            string? previousMuted = _mutedEndpointId;
            var previousPending = PendingReasonLocked;
            ApplyMute(_desiredMute ? _backend.GetDefaultMultimediaRenderEndpointId() : null);
            changed = !string.Equals(previousMuted, _mutedEndpointId, StringComparison.OrdinalIgnoreCase) ||
                previousPending != PendingReasonLocked;
        }
        if (changed)
            StateChanged?.Invoke();
    }

    private void OnProcessExit(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            _backend.DefaultRenderEndpointChanged -= OnDefaultRenderEndpointChanged;
            _backend.EndpointsChanged -= OnEndpointsChanged;
            try
            {
                if (_ownsJournal)
                {
                    _desiredMute = false;
                    ApplyMute(null);
                }
            }
            finally
            {
                _backend.Dispose();
                if (_journalLock is not null)
                {
                    _journalLock.Dispose();
                    _journalLock = null;
                    _ownsJournal = false;
                }
            }
        }
    }
}
