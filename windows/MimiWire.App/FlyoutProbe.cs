namespace MimiWire.App;

// The enumeration owns disposal. The flyout only holds the current request while it can cancel it.
internal sealed class FlyoutProbe
{
    private CancellationTokenSource? _current;

    internal CancellationTokenSource Start(CancellationToken lifetime)
    {
        Cancel();
        return _current = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    }

    internal bool IsCurrent(CancellationTokenSource request) => ReferenceEquals(_current, request);

    internal bool Clear(CancellationTokenSource request)
    {
        if (!IsCurrent(request)) return false;
        _current = null;
        return true;
    }

    internal void Cancel()
    {
        var request = _current;
        _current = null;
        request?.Cancel();
    }
}
