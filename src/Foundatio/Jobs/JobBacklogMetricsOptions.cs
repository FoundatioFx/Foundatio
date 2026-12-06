using System;
using System.Collections.Generic;

namespace Foundatio.Jobs;

/// <summary>
/// Settings for <see cref="FoundatioJobsBuilder.AddBacklogMetrics"/>: which job names it counts, besides those
/// registered in this process, and how often.
/// </summary>
public sealed class JobBacklogMetricsOptions
{
    /// <summary>
    /// How often every job name is counted. Defaults to 15 seconds. Each count is three <c>CountAsync</c> calls on the
    /// job store per name, so don't set it much shorter than your metrics are scraped or exported.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether to count the jobs <see cref="FoundatioJobsBuilder.RunJobsWhere"/> leaves out of this process, and those
    /// of the CRON schedules it leaves out. By default (null) only a process that runs none of the registered jobs
    /// counts them, such as the web app of a web and workers split, so that workers which each run a group of jobs
    /// don't all count every job name: their counts are the same, and each costs three store calls. Set it to true in
    /// one process that always runs when no process runs none, so the jobs of workers scaled to zero are still
    /// counted; set it to false to count only the jobs this process runs and those added here.
    /// </summary>
    public bool? CountLeftOut { get; set; }

    /// <summary>Job names counted besides those registered in this process.</summary>
    internal HashSet<string> JobNames { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Also counts the jobs of <typeparamref name="TJobOrArgs"/>, a job class or the arguments a job takes, such as one
    /// this process only enqueues and another runs, so an autoscaler can start the other from zero.
    /// </summary>
    public JobBacklogMetricsOptions AddJob<TJobOrArgs>() where TJobOrArgs : class => AddJob(Jobs.JobNames.Of<TJobOrArgs>());

    /// <summary>Also counts the jobs named <paramref name="jobName"/>.</summary>
    public JobBacklogMetricsOptions AddJob(string jobName)
    {
        JobNames.Add(Messaging.MessageTypeRegistry.ValidateName(jobName, nameof(jobName)));
        return this;
    }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Interval, TimeSpan.Zero, nameof(Interval));
    }
}
