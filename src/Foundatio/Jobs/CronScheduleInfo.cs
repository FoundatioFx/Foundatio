using System;
using System.Text.Json.Serialization;

namespace Foundatio.Jobs;

/// <summary>A CRON schedule registered in this process, as <see cref="JobsStatus.GetSchedules"/> returns it.</summary>
public sealed record CronScheduleInfo
{
    /// <summary>The schedule: its <see cref="CronJobOptions.Name"/>, which defaults to the job name.</summary>
    public required string Name { get; init; }

    /// <summary>The job each occurrence enqueues.</summary>
    public required string JobName { get; init; }

    /// <summary>The CRON expression, as registered.</summary>
    public required string CronExpression { get; init; }

    /// <summary>The time zone the expression is read in: <see cref="CronJobOptions.TimeZone"/>, UTC by default.</summary>
    /// <remarks>Not serialized; JSON carries <see cref="TimeZoneId"/>.</remarks>
    [JsonIgnore]
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>The id of <see cref="TimeZone"/>, for example "UTC" or "America/Chicago", as JSON carries it.</summary>
    public string TimeZoneId => TimeZone.Id;

    /// <summary>When the schedule's next occurrence is due, as of the call, or null when it has none.</summary>
    public DateTimeOffset? NextDue { get; init; }

    /// <summary>
    /// Whether this process schedules it. False when <see cref="FoundatioJobsBuilder.RunJobsWhere"/> left it out, or
    /// under the test harness, which triggers schedules explicitly. Some other process must then schedule it.
    /// </summary>
    public bool RunsHere { get; init; }
}
