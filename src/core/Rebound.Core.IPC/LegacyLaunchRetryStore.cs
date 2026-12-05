namespace Rebound.Core.IPC;

/// <summary>Ephemeral, bounded, single-use retries. Activation data never contains a command.</summary>
public sealed class LegacyLaunchRetryStore(TimeSpan? lifetime = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (LegacyLaunchRequest Request, DateTimeOffset Expires)> _requests = [];
    private readonly TimeSpan _lifetime = lifetime ?? TimeSpan.FromMinutes(5);

    public void Remember(LegacyLaunchResult result, LegacyLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!result.RequiresElevation || result.RequestId == Guid.Empty) return;
        if (!LegacyLaunchRequest.TryCreate(request.ExecutablePath, request.Arguments, out var validated)) return;
        lock (_gate)
        {
            foreach (var stale in _requests.Where(p => p.Value.Expires <= DateTimeOffset.UtcNow).Select(p => p.Key).ToArray())
                _requests.Remove(stale);
            if (_requests.Count >= 32) _requests.Remove(_requests.MinBy(p => p.Value.Expires).Key);
            _requests[result.RequestId] = (validated!, DateTimeOffset.UtcNow + _lifetime);
        }
    }

    public bool TryTake(Guid id, out LegacyLaunchRequest? request)
    {
        request = null;
        lock (_gate)
        {
            if (!_requests.Remove(id, out var entry) || entry.Expires <= DateTimeOffset.UtcNow) return false;
            request = entry.Request;
            return true;
        }
    }
}
