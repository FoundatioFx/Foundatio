using System;

namespace Foundatio.Messaging;

/// <summary>How the transactional outbox of <see cref="FoundatioMessagingBuilder.UseOutbox"/> dispatches its messages.</summary>
public sealed class OutboxOptions
{
    /// <summary>
    /// How often each process checks for messages that other processes committed, or that a crashed dispatcher left
    /// claimed. A commit in this process wakes its dispatcher at once. Defaults to 1 second. Each check is one indexed
    /// query.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The most messages one claim takes, from 1 to <see cref="MaxBatchSize"/>. Defaults to 100.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>The largest <see cref="BatchSize"/>: a store completes a batch in one statement, within the database's limit on parameters.</summary>
    public const int MaxBatchSize = 1000;

    /// <summary>
    /// How long a claimed message is hidden from other dispatchers while it is sent. A dispatcher that crashes leaves its
    /// messages to be sent again, with the same message ids, when the lease ends. Defaults to 30 seconds; keep it well
    /// above how long sending one <see cref="BatchSize"/> batch takes.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest wait before a message whose send failed is tried again. Retries back off from 1 second, doubling
    /// each attempt. Defaults to 1 minute.
    /// </summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(1);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PollInterval, TimeSpan.Zero, nameof(PollInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1, nameof(BatchSize));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BatchSize, MaxBatchSize, nameof(BatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(LeaseDuration, TimeSpan.FromSeconds(1), nameof(LeaseDuration));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetryDelay, TimeSpan.FromSeconds(1), nameof(MaxRetryDelay));
    }
}
