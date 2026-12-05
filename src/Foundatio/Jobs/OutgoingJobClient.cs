using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Jobs;

/// <summary>
/// Runs the app's <see cref="IOutgoingMiddleware"/> around every enqueue of <paramref name="inner"/>, in
/// <paramref name="scope"/>, the scope the client was resolved from (null for the root provider).
/// </summary>
internal sealed class OutgoingJobClient(JobClient inner, OutgoingPipeline pipeline, IServiceProvider? scope) : IJobClient
{
    public Task<JobHandle> EnqueueAsync<TArgs>(TArgs arguments, EnqueueOptions? options = null, CancellationToken cancellationToken = default) where TArgs : class
    {
        ArgumentNullException.ThrowIfNull(arguments);
        string name = inner.GetArgumentsName(arguments).Name;
        return pipeline.InvokeAsync(OutgoingKind.Enqueue, [], name, arguments, options?.Headers, scope,
            headers => inner.EnqueueAsync(arguments, WithHeaders(options, headers), cancellationToken), cancellationToken);
    }

    public Task<JobHandle> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default) where TJob : class, IJobHandler
    {
        string name = inner.GetJobName(typeof(TJob)).Name;
        return pipeline.InvokeAsync(OutgoingKind.Enqueue, [], name, null, options?.Headers, scope,
            headers => inner.EnqueueAsync<TJob>(WithHeaders(options, headers), cancellationToken), cancellationToken);
    }

    public Task<JobHandle> EnqueueByNameAsync(string jobName, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobName);
        return pipeline.InvokeAsync(OutgoingKind.Enqueue, [], jobName, null, options?.Headers, scope,
            headers => inner.EnqueueByNameAsync(jobName, WithHeaders(options, headers), cancellationToken), cancellationToken);
    }

    public Task<JobDetails?> GetAsync(string jobId, CancellationToken cancellationToken = default) => inner.GetAsync(jobId, cancellationToken);

    public Task<JobPage<JobDetails>> QueryAsync(JobQuery? query = null, CancellationToken cancellationToken = default) => inner.QueryAsync(query, cancellationToken);

    public Task<long> CountAsync(JobState? state = null, string? name = null, CancellationToken cancellationToken = default) => inner.CountAsync(state, name, cancellationToken);

    public Task<bool> CancelAsync(string jobId, CancellationToken cancellationToken = default) => inner.CancelAsync(jobId, cancellationToken);

    private static EnqueueOptions? WithHeaders(EnqueueOptions? options, IReadOnlyDictionary<string, string>? headers)
        => headers is null && options?.Headers is null ? options : options is null ? new EnqueueOptions { Headers = headers } : options with { Headers = headers };
}
