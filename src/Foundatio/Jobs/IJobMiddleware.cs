using System;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Jobs;

/// <summary>
/// Runs around every job this process runs, CRON and legacy jobs included, for cross-cutting work such as restoring a
/// tenant, a tracking id or a log scope from <see cref="IHandlerContext.Headers"/>, without a job base class. Register
/// it with <see cref="FoundatioJobsBuilder.UseMiddleware{TMiddleware}"/>; message handlers have their own,
/// <see cref="Messaging.IMessageMiddleware"/>, and a class may implement both.
/// </summary>
/// <remarks>
/// It runs once per run, inside the job's DI scope, so a scoped service it sets up is the one the job gets. Middleware
/// registered first runs outermost. Throwing fails the run as the job's own code would, and is retried by the retry
/// policy; returning without calling <c>next</c> skips the job, which then succeeds.
/// </remarks>
public interface IJobMiddleware
{
    /// <summary>Runs one attempt of a job; call <paramref name="next"/> to run the rest of the pipeline and then the job.</summary>
    /// <param name="arguments">The deserialized arguments, or null for a job without arguments.</param>
    /// <param name="context">The run's context, the same one the job gets.</param>
    /// <param name="next">Runs the middleware registered after this one, and then the job.</param>
    /// <param name="cancellationToken">The job's token: cancelled when the job is cancelled, at shutdown, or when its lease is lost.</param>
    Task InvokeAsync(object? arguments, IJobContext context, Func<Task> next, CancellationToken cancellationToken);
}
