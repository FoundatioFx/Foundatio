using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs.Store;
using Foundatio.Messaging;
using Foundatio.Messaging.Outbox;
using Foundatio.Serializer;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;

namespace Foundatio.Jobs;

internal sealed class JobClient : IJobClient, IDisposable
{
    private const int MaxCachedTypes = 1024;

    /// <summary>The <see cref="StagedMessage.Destination"/> prefix of a job enqueue staged in an outbox.</summary>
    private const string StagedJobPrefix = "job:";

    // Headers of a staged job that carry what JobInfo has and a staged message doesn't; removed when the job is created.
    private const string StagedCorrelationIdHeader = "foundatio-job-correlation-id";
    private const string StagedRunAtHeader = "foundatio-job-run-at";

    private readonly JobsRuntime _runtime;

    // Job names of argument types already checked not to be jobs, and of job types, so an enqueue does not reflect over the type again.
    private readonly ConcurrentDictionary<Type, EnqueuedJobName> _argumentNames = new();
    private readonly ConcurrentDictionary<Type, EnqueuedJobName> _jobNames = new();
    private readonly ConcurrentDictionary<string, EnqueuedJobName> _namedJobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reportedNotRunHere = new(StringComparer.Ordinal);
    private readonly UnrunJobWatch? _unrunJobs;
    private readonly ILogger _logger;

    public JobClient(JobsRuntime runtime)
    {
        _runtime = runtime;
        _logger = runtime.LoggerFactory.CreateLogger<JobClient>();

        // The test harness reports a queued job nothing in the app runs when a test waits for the app to be idle.
        _unrunJobs = runtime.Observer is null ? new UnrunJobWatch(runtime, _logger) : null;
    }

    public Task<JobHandle> EnqueueAsync<TArgs>(TArgs arguments, EnqueueOptions? options = null, CancellationToken cancellationToken = default) where TArgs : class
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var name = GetArgumentsName(arguments);
        return CreateAsync(name.Name, _runtime.Serializer.SerializeToBytes<object>(arguments), options, cancellationToken, keys: arguments as IHaveJobKeys, enqueuedName: name);
    }

    /// <summary>The job name of <paramref name="arguments"/>' runtime type, once it is known not to be a job.</summary>
    internal EnqueuedJobName GetArgumentsName(object arguments)
    {
        var type = arguments.GetType();
        if (_argumentNames.TryGetValue(type, out var name))
            return name;

        JobRegistration.ThrowIfJob(arguments, job => $"EnqueueAsync<{job}>()", nameof(arguments));
        return AddName(_argumentNames, type);
    }

    public Task<JobHandle> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default) where TJob : class, IJobHandler
    {
        var name = GetJobName(typeof(TJob));
        return CreateAsync(name.Name, ReadOnlyMemory<byte>.Empty, options, cancellationToken, enqueuedName: name);
    }

    /// <summary>The job name of a job type without arguments, once it is known to take no keys.</summary>
    internal EnqueuedJobName GetJobName(Type jobType)
    {
        if (!_jobNames.TryGetValue(jobType, out var name))
        {
            JobRegistration.ThrowIfJobHasKeys(jobType);
            name = AddName(_jobNames, jobType);
        }

        return name;
    }

    public Task<JobHandle> EnqueueByNameAsync(string jobName, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (!_namedJobs.TryGetValue(jobName ?? throw new ArgumentNullException(nameof(jobName)), out var name))
        {
            Messaging.MessageTypeRegistry.ValidateName(jobName, nameof(jobName));
            if (_runtime.Registrations.Jobs.TryGetValue(jobName, out var registration) && registration.ArgumentsType is { } argumentsType)
            {
                throw new ArgumentException($"Job {jobName} takes {argumentsType.Name} arguments, so it can't be enqueued by name. "
                    + "Enqueue its arguments with EnqueueAsync(arguments) instead.", nameof(jobName));
            }

            name = AddName(_namedJobs, jobName, jobName);
        }

        return CreateAsync(name.Name, ReadOnlyMemory<byte>.Empty, options, cancellationToken, enqueuedName: name);
    }

    private EnqueuedJobName AddName(ConcurrentDictionary<Type, EnqueuedJobName> names, Type type) => AddName(names, type, JobNaming.GetName(type, _runtime.Registrations.Conventions));

    private EnqueuedJobName AddName<TKey>(ConcurrentDictionary<TKey, EnqueuedJobName> names, TKey key, string jobName) where TKey : notnull
    {
        ThrowIfNeverRuns(jobName);
        WarnIfNotRunHere(jobName);

        // Past the cache's limit a name is not followed, since each enqueue would create a new one to follow.
        var name = new EnqueuedJobName(jobName, runsHere: _runtime.Jobs.ContainsKey(jobName) || names.Count >= MaxCachedTypes);
        return names.Count < MaxCachedTypes ? names.GetOrAdd(key, name) : name;
    }

    /// <summary>
    /// Throws when the store is private to this process (<see cref="FoundatioJobsBuilder.UseInMemory"/>) and this
    /// process doesn't run the job, since nothing else can.
    /// </summary>
    private void ThrowIfNeverRuns(string name)
    {
        if (!_runtime.StoreIsProcessLocal || _runtime.Jobs.ContainsKey(name))
            return;

        string reason = _runtime.Registrations.Jobs.ContainsKey(name)
            ? "RunJobsWhere leaves it out of this process"
            : "no job registered in this process runs it";
        throw new InvalidOperationException($"Job {name} would never run: the in-memory job store of UseInMemory() is private to this process, and {reason}. "
            + "Register the job with AddJob here, or use a store other processes share, such as UseRedis() or UseSqlServer().");
    }

    /// <summary>
    /// Warns once per job name when this process runs jobs but not this one: usually a forgotten <c>AddJob</c>. A
    /// process that runs no jobs is a producer, and its jobs are run elsewhere; a job registered here and left out by
    /// <c>RunJobsWhere</c> is run elsewhere on purpose.
    /// </summary>
    private void WarnIfNotRunHere(string name)
    {
        if (_runtime.Jobs.Count == 0 || _runtime.Registrations.Jobs.ContainsKey(name) || _reportedNotRunHere.Count >= MaxCachedTypes || !_reportedNotRunHere.TryAdd(name, 0))
            return;

        _logger.LogWarning("Enqueued job {JobName}, which no job registered in this process runs. It waits until a process that "
            + "registers it with AddJob runs it; if this process should, register the job here", name);
    }

    public async Task<JobDetails?> GetAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        return await _runtime.Store.GetAsync(jobId, cancellationToken).AnyContext() is { } job ? new JobDetails(job, _runtime.Serializer) : null;
    }

    public async Task<JobPage<JobDetails>> QueryAsync(JobQuery? query = null, CancellationToken cancellationToken = default)
    {
        query ??= new JobQuery();
        query.Validate();
        var page = await _runtime.Store.QueryAsync(query, cancellationToken).AnyContext();
        return new JobPage<JobDetails>(page.Jobs.Select(job => new JobDetails(job, _runtime.Serializer)).ToList(), page.ContinuationToken);
    }

    public Task<long> CountAsync(JobState? state = null, string? name = null, CancellationToken cancellationToken = default)
    {
        return _runtime.Store.CountAsync(state, name, cancellationToken);
    }

    public async Task<bool> CancelAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        if (!await _runtime.Store.RequestCancellationAsync(jobId, _runtime.Options.RetainFailedFor, cancellationToken).AnyContext())
            return false;

        // A worker elsewhere sees the request when it next renews the job's lease; this process's worker can cancel it now.
        _runtime.Worker?.RequestCancellation(jobId);
        return true;
    }

    internal Task<JobHandle> CreateAsync(string name, ReadOnlyMemory<byte> payload, EnqueueOptions? options, CancellationToken cancellationToken,
        string? scheduleName = null, DateTimeOffset? retainUntil = null, IHaveJobKeys? keys = null, EnqueuedJobName? enqueuedName = null)
    {
        if (options?.JobId is { } requestedId)
            ArgumentException.ThrowIfNullOrWhiteSpace(requestedId, nameof(options));
        if (options?.ConcurrencyKey is { } concurrencyKey)
            ArgumentException.ThrowIfNullOrWhiteSpace(concurrencyKey, nameof(options));
        if (options?.DeduplicationKey is { } deduplicationKey)
            ArgumentException.ThrowIfNullOrWhiteSpace(deduplicationKey, nameof(options));
        if (options is { Delay: not null, RunAt: not null })
            throw new ArgumentException("Set Delay or RunAt, not both.", nameof(options));

        var now = _runtime.TimeProvider.GetUtcNow();
        var runAt = options?.RunAt;
        var availableAfter = options?.Delay ?? TimeSpan.Zero;
        var availableAt = runAt ?? now.Add(availableAfter);
        var job = new JobInfo
        {
            Id = options?.JobId ?? Guid.NewGuid().ToString("N"),
            Name = name,
            Payload = payload,
            CorrelationId = options?.CorrelationId ?? MessageContext.Current?.CorrelationId ?? JobRunContext.Current?.CorrelationId ?? Activity.Current?.Id,
            ScheduleName = scheduleName,
            ConcurrencyKey = options?.ConcurrencyKey ?? ValidateKey(keys, keys?.ConcurrencyKey, nameof(IHaveJobKeys.ConcurrencyKey)),
            DeduplicationKey = options?.DeduplicationKey ?? ValidateKey(keys, keys?.DeduplicationKey, nameof(IHaveJobKeys.DeduplicationKey)),
            Headers = CreateHeaders(options),
            CreatedAt = now,
            UpdatedAt = now,
            AvailableAt = availableAt,
            ScheduledFor = runAt ?? default,
            RetainUntil = retainUntil
        };

        // A CRON occurrence is never part of the app's transaction, whichever flow the scheduler runs in.
        var scope = scheduleName is null ? TransactionalScope.Current : null;
        TimeSpan? delay = runAt is null ? availableAfter : null;
        bool throwIfExists = options?.JobId is null;
        if (scope is not null)
        {
            if (scope.OutboxWriter is { } writer)
                return StageAsync(writer, job, delay, cancellationToken);

            if (_runtime.Store is not ITransactionalScopeParticipant participant || !participant.CanJoin(scope))
            {
                if (_runtime.Store is not InMemoryJobStore || !scope.ReportsOutcome)
                    throw CannotJoin(scope, name);

                if (!CreateAfterCommit(scope, job, delay, throwIfExists, enqueuedName))
                    throw CannotJoin(scope, name);

                return Task.FromResult(new JobHandle(job.Id, this));
            }
        }

        return CreateInStoreAsync(job, delay, throwIfExists, reportsHealth: scheduleName is null, enqueuedName, scope, cancellationToken);
    }

    /// <summary>Gives a job enqueue to the open scope's outbox writer, to be created once its unit of work commits.</summary>
    private async Task<JobHandle> StageAsync(IOutboxWriter writer, JobInfo job, TimeSpan? delay, CancellationToken cancellationToken)
    {
        await writer.WriteAsync([Stage(job, delay)], cancellationToken).AnyContext();
        return new JobHandle(job.Id, this);
    }

    /// <summary>
    /// Creates <paramref name="job"/> in the store, <paramref name="availableAfter"/> from now on the store's clock, or
    /// at its <see cref="JobInfo.AvailableAt"/> when that is null, and wakes the worker. Returns the handle of the job
    /// created, or of the waiting job with the same deduplication key. When <paramref name="scope"/>'s transaction holds
    /// the write, the worker is woken and the enqueue counted once it commits. <paramref name="reportsHealth"/> records
    /// the outcome in <see cref="JobsRuntime.Enqueues"/>; the scheduler's and the outbox's creates report their own status.
    /// </summary>
    private async Task<JobHandle> CreateInStoreAsync(JobInfo job, TimeSpan? availableAfter, bool throwIfExists, bool reportsHealth, EnqueuedJobName? enqueuedName,
        TransactionalScope? scope, CancellationToken cancellationToken)
    {
        // An immediate or delayed job is timed by the store's clock; this process's may be off it.
        string? id;
        try
        {
            id = await _runtime.Store.CreateAsync(job, availableAfter, cancellationToken).AnyContext();
        }
        catch (Exception ex) when (reportsHealth && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _runtime.Enqueues.OnFailed(ex);
            throw;
        }

        if (reportsHealth)
            _runtime.Enqueues.OnSucceeded();
        if (id is null && throwIfExists)
            throw new InvalidOperationException($"A job with the generated id {job.Id} already exists.");

        if (id == job.Id)
        {
            if (scope is null || !OnCreatedAfterCommit(scope, job, enqueuedName))
                OnCreated(job, enqueuedName);
        }
        else if (id is not null && _logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Job {JobName} with deduplication key {DeduplicationKey} is already waiting as job {JobId}", job.Name, job.DeduplicationKey, id);
        }

        return new JobHandle(id ?? job.Id, this);
    }

    // The closures below are in methods of their own, so they are allocated only for an enqueue in a scope.
    private bool CreateAfterCommit(TransactionalScope scope, JobInfo job, TimeSpan? delay, bool throwIfExists, EnqueuedJobName? enqueuedName)
        => scope.TryAfterCommit(() => (Task)CreateInStoreAsync(job, delay, throwIfExists, reportsHealth: true, enqueuedName, null, CancellationToken.None));

    private bool OnCreatedAfterCommit(TransactionalScope scope, JobInfo job, EnqueuedJobName? enqueuedName)
        => scope.TryAfterCommit(() =>
        {
            OnCreated(job, enqueuedName);
            return Task.CompletedTask;
        });

    private void OnCreated(JobInfo job, EnqueuedJobName? enqueuedName)
    {
        JobsInstruments.Enqueued.Add(1, new KeyValuePair<string, object?>(JobsInstruments.JobName, job.Name));
        _runtime.SignalWorkAvailable();
        if (enqueuedName is { NeedsCheck: true })
            _unrunJobs?.OnCreated(enqueuedName, job);
    }

    private InvalidOperationException CannotJoin(TransactionalScope scope, string name)
    {
        string store = _runtime.Store is InMemoryJobStore ? "the in-memory job store" : $"the job store ({_runtime.Store.GetType().Name})";
        return new InvalidOperationException($"Can't enqueue job {name} in the open {scope.GetType().Name}: {store} doesn't join its transaction"
            + (_runtime.Store is InMemoryJobStore
                ? ", and can hold the job until the transaction commits only for a scope that reports when it commits, such as SqlServerTransactionScope.Begin(connection). "
                : ", so the job would run even if the transaction rolled back. ")
            + "Enqueue it after the commit, or stage it in the outbox (Foundatio.EntityFrameworkCore's IOutbox.Begin(db)), which works with every job store.");
    }

    /// <summary>Whether <paramref name="destination"/> is a <see cref="StagedMessage.Destination"/> of a job enqueue.</summary>
    internal static bool IsStagedJob(string destination) => destination.StartsWith(StagedJobPrefix, StringComparison.Ordinal);

    /// <summary>A job enqueue as an outbox stores it, until <see cref="CreateStagedAsync"/> creates the job after the commit.</summary>
    private static StagedMessage Stage(JobInfo job, TimeSpan? availableAfter)
    {
        bool runsAt = availableAfter is null;
        var headers = new Dictionary<string, string>(job.Headers.Count + 2, StringComparer.Ordinal);
        foreach (var (key, value) in job.Headers)
            headers[key] = value;
        if (job.CorrelationId is not null)
            headers[StagedCorrelationIdHeader] = job.CorrelationId;
        if (runsAt)
            headers[StagedRunAtHeader] = "true";

        return new StagedMessage
        {
            Id = job.Id,
            Destination = StagedJobPrefix + job.Name,
            MessageType = job.Name,
            Body = job.Payload,
            Headers = headers,
            DeliverAt = runsAt || availableAfter > TimeSpan.Zero ? job.AvailableAt : null,
            GroupKey = job.ConcurrencyKey,
            DeduplicationId = job.DeduplicationKey,
            CreatedAt = job.CreatedAt
        };
    }

    /// <summary>
    /// Creates a job an outbox staged, once its transaction committed: at the time it was enqueued for, or after what is
    /// left of its delay. A job that already exists, because an earlier dispatch created it, is left as it is.
    /// </summary>
    internal async Task CreateStagedAsync(StagedMessage staged, CancellationToken cancellationToken)
    {
        if (!IsStagedJob(staged.Destination))
            throw new FormatException($"Outbox destination \"{staged.Destination}\" is not a job.");

        string name = staged.Destination[StagedJobPrefix.Length..];
        Messaging.MessageTypeRegistry.ValidateName(name, nameof(staged));
        var headers = new Dictionary<string, string>(staged.Headers.Count, StringComparer.Ordinal);
        foreach (var (key, value) in staged.Headers)
        {
            if (key is not StagedCorrelationIdHeader and not StagedRunAtHeader)
                headers[key] = value;
        }

        bool runsAt = staged.Headers.ContainsKey(StagedRunAtHeader);
        var now = _runtime.TimeProvider.GetUtcNow();
        var availableAt = staged.DeliverAt ?? staged.CreatedAt;
        var job = new JobInfo
        {
            Id = staged.Id,
            Name = name,
            Payload = staged.Body,
            CorrelationId = staged.Headers.GetValueOrDefault(StagedCorrelationIdHeader),
            ConcurrencyKey = staged.GroupKey,
            DeduplicationKey = staged.DeduplicationId,
            Headers = headers,
            CreatedAt = staged.CreatedAt,
            UpdatedAt = now,
            AvailableAt = runsAt ? availableAt : (availableAt > now ? availableAt : now),
            ScheduledFor = runsAt ? availableAt : default
        };

        var remaining = availableAt - now;
        TimeSpan? delay = runsAt ? null : remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        await CreateInStoreAsync(job, delay, throwIfExists: false, reportsHealth: false, enqueuedName: null, scope: null, cancellationToken).AnyContext();
    }

    public void Dispose() => _unrunJobs?.Dispose();

    /// <summary>Returns a key the arguments chose, or throws when it is blank.</summary>
    internal static string? ValidateKey(IHaveJobKeys? keys, string? key, string member)
    {
        if (key is not null && String.IsNullOrWhiteSpace(key))
            throw new ArgumentException($"{keys!.GetType().Name}'s IHaveJobKeys.{member} is blank. Return null for no key.", "arguments");

        return key;
    }

    /// <summary>The caller's headers, plus the current activity's W3C trace context unless the caller set a <c>traceparent</c>.</summary>
    private static IReadOnlyDictionary<string, string> CreateHeaders(EnqueueOptions? options)
    {
        Dictionary<string, string>? headers = null;
        if (options?.Headers is { Count: > 0 } requested)
        {
            headers = new Dictionary<string, string>(requested.Count + 2, StringComparer.Ordinal);
            foreach (var (name, value) in requested)
            {
                if (String.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Header names cannot be empty.", nameof(options));
                if (value is null)
                    throw new ArgumentException($"Header {name} has no value.", nameof(options));

                headers[name] = value;
            }
        }

        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C, Id: { } traceParent } activity && headers?.ContainsKey(KnownHeaders.TraceParent) != true)
        {
            headers ??= new Dictionary<string, string>(2, StringComparer.Ordinal);
            headers[KnownHeaders.TraceParent] = traceParent;
            if (!String.IsNullOrEmpty(activity.TraceStateString))
                headers.TryAdd(KnownHeaders.TraceState, activity.TraceStateString);
        }

        return headers ?? (IReadOnlyDictionary<string, string>)ReadOnlyDictionary<string, string>.Empty;
    }
}
