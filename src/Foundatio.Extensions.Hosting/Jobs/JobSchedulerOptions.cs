using System.Threading;

namespace Foundatio.Extensions.Hosting.Jobs;

public class JobSchedulerOptions
{
    /// <summary>
    /// Whether this process starts scheduled jobs. Set it to <c>false</c> on processes that only need to see and manage
    /// jobs, such as a web front end, while dedicated job processes run them. Such a process keeps distributed job state
    /// current, and <see cref="IJobManager.RunJobAsync(string, CancellationToken)"/> asks the processes that run jobs to
    /// start the job instead of running it here. Requires an <see cref="Foundatio.Messaging.IMessageBus"/> shared with them.
    /// </summary>
    public bool RunJobs { get; set; } = true;
}
