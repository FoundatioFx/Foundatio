using System;

namespace Foundatio.Jobs;

/// <summary>How a CRON schedule is faring across every instance, read from the job store by <see cref="JobsStatus.GetScheduleHealthAsync"/>.</summary>
public sealed record CronScheduleHealth
{
    /// <summary>The schedule: its <see cref="CronJobOptions.Name"/>, which defaults to the job name.</summary>
    public required string ScheduleName { get; init; }

    /// <summary>How recent an occurrence that succeeded must be for the schedule not to be overdue.</summary>
    public required TimeSpan SucceededWithin { get; init; }

    /// <summary>
    /// The job of the newest occurrence scheduled in the last <see cref="SucceededWithin"/> that has succeeded, on
    /// whichever instance ran it, or null when none has. Its <see cref="JobDetails.ScheduledFor"/> is the occurrence and
    /// its <see cref="JobDetails.CompletedAt"/> when it succeeded.
    /// </summary>
    public JobDetails? LastSucceeded { get; init; }

    /// <summary>
    /// The job of the newest occurrence scheduled in the last <see cref="SucceededWithin"/> that the store keeps, in
    /// whatever state it is: queued, running, succeeded, failed or cancelled; null when it keeps none. It is
    /// <see cref="LastSucceeded"/> when the newest occurrence succeeded. Only the newest 16 occurrences in the window are read.
    /// </summary>
    public JobDetails? LatestOccurrence { get; init; }

    /// <summary>When the schedule's next occurrence is due, or null when it has none.</summary>
    public DateTimeOffset? NextDue { get; init; }

    /// <summary>
    /// No occurrence has succeeded in the window, but the schedule is new: none of its jobs has failed or been cancelled
    /// and it has been known for less than <see cref="SucceededWithin"/>, by this process since it set up its jobs and by
    /// the store since the oldest of the schedule's jobs it keeps. So a fresh job store doesn't report an hourly or daily
    /// schedule as failing until its first occurrence.
    /// </summary>
    public bool IsNew { get; init; }

    /// <summary>No occurrence scheduled in the last <see cref="SucceededWithin"/> has succeeded, and the schedule is not new.</summary>
    public bool IsOverdue => LastSucceeded is null && !IsNew;
}
