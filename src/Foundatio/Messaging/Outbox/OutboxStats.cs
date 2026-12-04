using System;

namespace Foundatio.Messaging.Outbox;

/// <summary>What a transactional outbox holds: see <see cref="IOutboxStore.GetStatsAsync"/>.</summary>
public sealed record OutboxStats
{
    /// <summary>Committed messages not sent yet, including those being sent and retries waiting out their delay.</summary>
    public long Pending { get; init; }

    /// <summary>Messages that can never be sent, kept until the application deletes or releases them.</summary>
    public long Parked { get; init; }

    /// <summary>When the oldest pending message was sent through the outbox, or null when none is pending.</summary>
    public DateTimeOffset? OldestPendingAt { get; init; }
}
