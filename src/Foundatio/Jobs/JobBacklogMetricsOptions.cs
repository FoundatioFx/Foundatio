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
