using System;
using System.Collections.Generic;

namespace Foundatio.Jobs;

/// <summary>Everything added by every <c>AddFoundatioJobs</c> call, read when the host starts.</summary>
internal sealed class JobsRegistrations
{
    public Dictionary<string, JobRegistration> Jobs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CronSchedule> Schedules { get; } = new(StringComparer.Ordinal);

    /// <summary>How jobs without a <see cref="JobAttribute.Name"/> are named, from <see cref="FoundatioJobsBuilder.UseJobConventions"/>.</summary>
    public JobConventions? Conventions { get; set; }

    /// <summary>Resolve each <see cref="IJobMiddleware"/> from a run's scope, outermost first.</summary>
    public List<Func<IServiceProvider, IJobMiddleware>> Middleware { get; } = [];

    /// <summary>The <see cref="FoundatioJobsBuilder.RunJobsWhere"/> predicates; a job or schedule runs here when all of them allow it.</summary>
    public List<Func<IServiceProvider, JobRegistrationInfo, bool>> RunFilters { get; } = [];
}
