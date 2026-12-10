using MimiWire.Core.Config;
using MimiWire.Core.Session;

namespace MimiWire.Core.Audio;

internal sealed class S1OutputRoute(string? selectedId)
{
    private string? _lastFriendlyName;
    private bool _fallbackRequested;

    internal bool FollowsDefault => selectedId is null || _fallbackRequested;
    internal S1EndpointLost? Loss { get; private set; }

    internal void ApplyDisconnectBehavior(ExplicitOutputDisconnectBehavior behavior)
    {
        if (behavior == ExplicitOutputDisconnectBehavior.Stop)
            _fallbackRequested = false;
    }

    private void ExplicitReady(RenderEndpoint endpoint)
    {
        _lastFriendlyName = endpoint.FriendlyName;
        _fallbackRequested = false;
        Loss = null;
    }

    internal bool ExplicitUnavailable(ExplicitOutputDisconnectBehavior behavior)
    {
        if (Loss is null || Loss.FellBackToSystemDefault && behavior == ExplicitOutputDisconnectBehavior.Stop)
            Loss = new S1EndpointLost(selectedId!, _lastFriendlyName, false);
        return _fallbackRequested = behavior == ExplicitOutputDisconnectBehavior.FallbackToSystemDefault;
    }

    internal EndpointStatus Resolve(string? defaultId, ExplicitOutputDisconnectBehavior behavior,
        Func<string?, RenderEndpoint?> openOutput)
    {
        if (FollowsDefault)
            return Report(openOutput(defaultId));

        var endpoint = openOutput(selectedId);
        if (endpoint is not null)
            ExplicitReady(endpoint);
        else if (ExplicitUnavailable(behavior) && !string.Equals(selectedId, defaultId, StringComparison.OrdinalIgnoreCase))
            endpoint = openOutput(defaultId);
        return Report(endpoint);
    }

    internal EndpointStatus Report(RenderEndpoint? endpoint, string? detail = null)
    {
        bool fallbackOpened = FollowsDefault && endpoint is not null;
        if (Loss is { } loss && loss.FellBackToSystemDefault != fallbackOpened)
            Loss = loss with { FellBackToSystemDefault = fallbackOpened };
        var state = endpoint is null ? OutputEndpointState.EndpointMissing :
            FollowsDefault ? OutputEndpointState.FollowingDefault : OutputEndpointState.Ready;
        return new EndpointStatus(state, endpoint, endpoint is null ? detail ?? "Selected audio output is unavailable." : null, Loss);
    }
}
