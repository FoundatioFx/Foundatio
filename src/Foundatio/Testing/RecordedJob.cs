using System.Collections.Generic;
using Foundatio.Jobs;

namespace Foundatio.Testing;

/// <summary>One finished run of a job, recorded by <see cref="FoundatioTestHarness"/>.</summary>
public sealed record RecordedJob
{
    /// <summary>The job's id, the same on every attempt.</summary>
    public required string JobId { get; init; }
    /// <summary>The job's stable name.</summary>
    public required string JobName { get; init; }

    /// <summary>The job's arguments, or null for a job without arguments.</summary>
    public object? Arguments { get; init; }

    /// <summary>
    /// <see cref="JobState.Succeeded"/>, <see cref="JobState.Failed"/> or <see cref="JobState.Cancelled"/>; or
    /// <see cref="JobState.Queued"/> when the run failed and will be retried, or was interrupted by shutdown.
    /// </summary>
    public required JobState State { get; init; }

    /// <summary>The attempt this run was, starting at 1.</summary>
    public int Attempt { get; init; }

    /// <summary>The job's message when the run ended: its result or cancellation message, or its last progress message.</summary>
    public string? Message { get; init; }

    /// <summary>The job's last reported percentage when the run ended, from this run or an earlier one, or null.</summary>
    public int? Progress { get; init; }

    /// <summary>The run's error when it failed or will be retried, otherwise null.</summary>
    public string? Error { get; init; }
    /// <summary>The correlation id the job was enqueued with, or null.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// The headers the job was enqueued with, as the job sees them in <see cref="IHandlerContext.Headers"/>: the caller's
    /// <see cref="EnqueueOptions.Headers"/> and what outgoing middleware stamped, with the W3C trace context. Empty when there are none.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;

    /// <summary>The CRON schedule that created the job, if any.</summary>
    public string? ScheduleName { get; init; }
}
