using System;
using System.Threading;

namespace Foundatio.Utility;

/// <summary>
/// Whether this process's sends, publishes or job enqueues are failing: failing from the first failure until the next
/// success, so a process that only produces reports a broker or store it can't reach. Cheap on success.
/// </summary>
internal sealed class OutgoingHealth(string name, TimeProvider timeProvider)
{
    private readonly System.Threading.Lock _lock = new();
    private volatile bool _failing;
    private DateTimeOffset? _failingSince;
    private string? _lastError;
    private DateTimeOffset? _lastErrorAt;

    public void OnSucceeded()
    {
        if (!_failing)
            return;

        lock (_lock)
        {
            _failing = false;
            _failingSince = null;
        }
    }

    public void OnFailed(Exception exception)
    {
        var now = timeProvider.GetUtcNow();
        lock (_lock)
        {
            _failingSince ??= now;
            _lastError = $"{exception.GetType().Name}: {exception.Message}";
            _lastErrorAt = now;
            _failing = true;
        }
    }

    /// <summary>The status while failing, as a component named <c>name</c>; null while the latest attempt succeeded.</summary>
    public ProcessingStatus? GetStatus()
    {
        if (!_failing)
            return null;

        lock (_lock)
        {
            return _failingSince is { } since
                ? new ProcessingStatus { Name = name, State = ProcessingState.Running, FailingSince = since, LastError = _lastError, LastErrorAt = _lastErrorAt }
                : null;
        }
    }
}
