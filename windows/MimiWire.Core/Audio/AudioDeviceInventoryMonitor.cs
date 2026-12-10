namespace MimiWire.Core.Audio;

[Flags]
public enum AudioDeviceInventoryChange { None = 0, Render = 1, Capture = 2, All = Render | Capture }

internal sealed class AudioDeviceInventoryMonitor(Action<AudioDeviceInventoryChange> changed,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private ITimer? _timer;
    private AudioDeviceInventoryChange _pending;
    private bool _disposed;

    internal void Signal(AudioDeviceInventoryChange change)
    {
        lock (_gate)
        {
            if (_disposed || change == AudioDeviceInventoryChange.None)
                return;
            bool schedule = _pending == AudioDeviceInventoryChange.None;
            _pending |= change;
            if (schedule)
            {
                _timer ??= (timeProvider ?? TimeProvider.System).CreateTimer(_ => Publish(), null,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _timer.Change(TimeSpan.FromMilliseconds(150), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void Publish()
    {
        AudioDeviceInventoryChange next;
        lock (_gate)
        {
            if (_disposed)
                return;
            next = _pending;
            _pending = AudioDeviceInventoryChange.None;
        }
        if (next != AudioDeviceInventoryChange.None)
            changed(next);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return _timer?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }
}
