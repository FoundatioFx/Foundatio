using System;
using System.Collections.Generic;

namespace Foundatio.Utility;

/// <summary>A snapshot of one background loop, for health checks and diagnostics.</summary>
public sealed record ProcessingStatus
{
    private static readonly IReadOnlyDictionary<string, int> EmptyCounts = new Dictionary<string, int>();

    /// <summary>
    /// The source a message processor receives from (for example <c>queue:orders</c> or
    /// <c>subscription:orders/billing</c>), <c>worker</c> for the job worker, or <c>scheduler</c> for the CRON scheduler.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>Whether the loop is starting, running, stopped or faulted.</summary>
    public required ProcessingState State { get; init; }

    /// <summary>
    /// Messages being handled or settled, or jobs running, right now. Messages in <see cref="Buffered"/> and
    /// <see cref="Held"/> are not counted.
    /// </summary>
    public int Active { get; init; }

    /// <summary>
    /// For a message processor, messages held in-process, leased and renewed, while they wait out a retry delay the
    /// broker can't apply (see <see cref="Foundatio.Messaging.Transport.TransportCapabilities.MinRetryDelay"/>). The
    /// broker counts them as unsettled, like <see cref="Buffered"/>: in flight on SQS and Redis.
    /// </summary>
    public int Held { get; init; }

    /// <summary>
    /// For a message processor that reads ahead (<see cref="Foundatio.Messaging.Transport.TransportCapabilities.ReceiveAhead"/>),
    /// messages received and waiting, leased and renewed, for a free handler slot. The broker counts them as unsettled:
    /// in flight on SQS and Redis, queued on Service Bus.
    /// </summary>
    public int Buffered { get; init; }

    /// <summary>For the job worker, the running jobs of every registered job name.</summary>
    public IReadOnlyDictionary<string, int> ActiveByName { get; init; } = EmptyCounts;

    /// <summary>
    /// When the current run of consecutive receive, claim or scheduling errors began, or when a message processor
    /// started failing to dead-letter messages. Null when the last attempt succeeded. Errors are retried with backoff,
    /// so a short run of failures is usually transient.
    /// </summary>
    public DateTimeOffset? FailingSince { get; init; }

    /// <summary>The most recent error, kept after recovery for diagnostics.</summary>
    public string? LastError { get; init; }

    /// <summary>When <see cref="LastError"/> happened, or null when there has been no error.</summary>
    public DateTimeOffset? LastErrorAt { get; init; }
}
