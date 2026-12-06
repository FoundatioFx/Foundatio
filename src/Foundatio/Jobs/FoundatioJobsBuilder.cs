using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Foundatio.Jobs.Cronos;
using Foundatio.Jobs.Store;
using Foundatio.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Foundatio.Jobs;

/// <summary>Configures Foundatio jobs. Every call to <c>AddFoundatioJobs</c> adds to the same configuration.</summary>
public sealed class FoundatioJobsBuilder
{
    private readonly JobsRegistrations _registrations;

    internal FoundatioJobsBuilder(IServiceCollection services, JobsRegistrations registrations)
    {
        Services = services;
        _registrations = registrations;
    }

    /// <summary>The service collection being configured, for provider extensions that register their own services.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Stores jobs in memory. They are lost when the process stops, and are not shared between processes.</summary>
    public FoundatioJobsBuilder UseInMemory()
    {
        UseStore(sp => new InMemoryJobStore(JobsOptions.ResolveTimeProvider(sp)));
        if (!TestHarnessRegistration.IsRegistered(Services))
            Services.AddSingleton<ProcessLocalJobStore>();

        return this;
    }

    /// <summary>Uses a store you create and dispose yourself, for example one shared by several hosts in a test.</summary>
    /// <remarks>Ignored when <c>AddFoundatioTestHarness()</c> is registered, before or after this call: the harness owns the store.</remarks>
    public FoundatioJobsBuilder UseStore(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (TestHarnessRegistration.IsRegistered(Services))
            return this;

        Services.RemoveAll<ProcessLocalJobStore>();
        Services.RemoveAll<IJobStore>();
        Services.AddSingleton(store);
        return this;
    }

    /// <summary>Uses a store created, and disposed, by the service provider.</summary>
    /// <remarks>Ignored when <c>AddFoundatioTestHarness()</c> is registered, before or after this call: the harness owns the store.</remarks>
    public FoundatioJobsBuilder UseStore(Func<IServiceProvider, IJobStore> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (TestHarnessRegistration.IsRegistered(Services))
            return this;

        Services.RemoveAll<ProcessLocalJobStore>();
        Services.ReplaceSingleton(factory);
        return this;
    }

    /// <summary>
    /// Changes <see cref="JobsOptions"/>. The same as <c>services.Configure&lt;JobsOptions&gt;(configure)</c>:
    /// callbacks from both, and options bound from configuration, run in the order they were added when jobs are
    /// first resolved.
    /// </summary>
    public FoundatioJobsBuilder Configure(Action<JobsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Services.Configure(configure);
        return this;
    }

    /// <summary>
    /// Names every job that doesn't name itself with <see cref="JobAttribute.Name"/>, for example after its module,
    /// so moving a class doesn't rename its job: a job class, an arguments type, and the legacy job a
    /// <see cref="LegacyJob{TJob}"/> runs. Set the same conventions in every service that shares the jobs, before
    /// registering any job or schedule. Each call changes the same <see cref="JobConventions"/>.
    /// </summary>
    /// <remarks>
    /// The names apply wherever this app names a job: registrations, enqueues, CRON schedules (whose default name is the
    /// job's), <see cref="AddBacklogMetrics"/> and the CRON health check of a job type (added after
    /// <c>AddFoundatioJobs</c>). <see cref="JobNames.Of{TJob}"/>, which knows no app's conventions, still gives the default name.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A job or schedule is already registered, with the name it had before.</exception>
    /// <example>
    /// <code>
    /// j.UseJobConventions(c => c.Name = type => $"{type.Namespace!.Split('.')[1].ToLowerInvariant()}.{type.Name}");
    /// </code>
    /// </example>
    public FoundatioJobsBuilder UseJobConventions(Action<JobConventions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (_registrations.Jobs.Count > 0 || _registrations.Schedules.Count > 0)
        {
            throw new InvalidOperationException("Call UseJobConventions before registering any job or CRON schedule: "
                + $"{String.Join(", ", _registrations.Jobs.Keys.Concat(_registrations.Schedules.Keys).Distinct().Take(5))} already have their names.");
        }

        configure(_registrations.Conventions ??= new JobConventions());
        return this;
    }

    /// <summary>
    /// Runs <typeparamref name="TMiddleware"/> around every job this process runs, for each attempt, resolved from the
    /// run's DI scope; see <see cref="IJobMiddleware"/>. Middleware added first runs outermost.
    /// </summary>
    /// <remarks>
    /// <typeparamref name="TMiddleware"/> is registered as a scoped service unless the app registered it, so
    /// <c>ValidateOnBuild</c> reports a missing dependency when the host is built.
    /// </remarks>
    public FoundatioJobsBuilder UseMiddleware<TMiddleware>() where TMiddleware : class, IJobMiddleware
    {
        Services.TryAddScoped<TMiddleware>();
        _registrations.Middleware.Add(static services => ActivatorUtilities.GetServiceOrCreateInstance<TMiddleware>(services));
        return this;
    }

    /// <summary>
    /// Runs <paramref name="middleware"/> around every job this process runs, for each attempt; see
    /// <see cref="IJobMiddleware.InvokeAsync"/> for its arguments. Middleware added first runs outermost. It reads the
    /// run's scoped services from <see cref="IHandlerContext.Services"/>.
    /// </summary>
    public FoundatioJobsBuilder UseMiddleware(Func<object?, IJobContext, Func<Task>, CancellationToken, Task> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        var instance = new DelegateJobMiddleware(middleware);
        _registrations.Middleware.Add(_ => instance);
        return this;
    }

    /// <summary>
    /// Runs <typeparamref name="TMiddleware"/> around every job this app enqueues and every message it sends or
    /// publishes, resolved from the caller's DI scope; see <see cref="IOutgoingMiddleware"/>. It is the sending side of
    /// <see cref="UseMiddleware{TMiddleware}"/>, for example to stamp a tenant id that a job middleware restores.
    /// Register it once, here or on the messaging builder; middleware added first runs outermost.
    /// </summary>
    /// <remarks>
    /// <typeparamref name="TMiddleware"/> is registered as a scoped service unless the app registered it. A type added
    /// again, through either builder, is ignored. CRON occurrences, which no caller enqueues, don't go through it.
    /// </remarks>
    public FoundatioJobsBuilder UseOutgoingMiddleware<TMiddleware>() where TMiddleware : class, IOutgoingMiddleware
    {
        OutgoingMiddlewareRegistrations.GetOrAdd(Services).Add<TMiddleware>(Services);
        return this;
    }

    /// <summary>
    /// Runs <paramref name="middleware"/> around every job this app enqueues and every message it sends or publishes;
    /// see <see cref="IOutgoingMiddleware"/>. It reads the caller's scoped services from <see cref="OutgoingContext.Services"/>.
    /// Middleware added first runs outermost.
    /// </summary>
    public FoundatioJobsBuilder UseOutgoingMiddleware(Func<OutgoingContext, Func<Task>, CancellationToken, Task> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        OutgoingMiddlewareRegistrations.GetOrAdd(Services).Add(middleware);
        return this;
    }

    private sealed class DelegateJobMiddleware(Func<object?, IJobContext, Func<Task>, CancellationToken, Task> middleware) : IJobMiddleware
    {
        public Task InvokeAsync(object? arguments, IJobContext context, Func<Task> next, CancellationToken cancellationToken)
            => middleware(arguments, context, next, cancellationToken);
    }

    /// <summary>
    /// Publishes how many jobs of each name wait, run and have failed as an OpenTelemetry gauge on the <c>Foundatio</c>
    /// meter, for dashboards, alerts and autoscalers such as KEDA: <c>foundatio.jobs.count</c> by <c>foundatio.job.name</c>
    /// and <c>foundatio.job.state</c> (<c>queued</c>, <c>running</c>, <c>failed</c>). It joins the message backlog
    /// gauges of the messaging builder's <c>AddBacklogMetrics</c>. Off unless added.
    /// </summary>
    /// <remarks>
    /// Counts the jobs of every name this process runs, of the jobs its CRON schedules enqueue, and those
    /// <paramref name="configure"/> adds, plus, in a process that runs none of the registered jobs (or as
    /// <see cref="JobBacklogMetricsOptions.CountLeftOut"/> says), those <see cref="RunJobsWhere"/> leaves out, every
    /// <see cref="JobBacklogMetricsOptions.Interval"/> while the host runs, from the job store; the gauge reports the
    /// latest counts. <c>queued</c> includes jobs waiting for a delay or a retry; <c>failed</c> counts failed jobs the
    /// store still keeps (<see cref="JobsOptions.RetainFailedFor"/>). Every process that adds it reports the same
    /// counts, so aggregate them with <c>max</c>, not <c>sum</c>. A name whose count fails is logged as a warning and
    /// reports nothing until its next count.
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddFoundatioJobs(j => j
    ///     .UseRedis()
    ///     .AddJob&lt;GenerateReportJob&gt;()
    ///     .AddBacklogMetrics(b => b.AddJob&lt;ExportArgs&gt;()));   // enqueued here, run by another deployment
    /// </code>
    /// </example>
    public FoundatioJobsBuilder AddBacklogMetrics(Action<JobBacklogMetricsOptions>? configure = null)
    {
        Services.AddOptions<JobBacklogMetricsOptions>();
        if (configure is not null)
            Services.Configure(configure);
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, JobBacklogMetrics>());
        return this;
    }

    /// <summary>
    /// Runs only the registered jobs and CRON schedules <paramref name="predicate"/> allows in this process, decided
    /// when the host starts, with the app's services, so which work a process runs can come from options or
    /// configuration that isn't known yet while services are registered (such as configuration a test host adds).
    /// Register every job and schedule in every process, and let the predicate pick: for example, a web process that
    /// runs none and workers that each run a group. It is called once for each job name and once for each schedule;
    /// each call to this method adds a condition, and a job or schedule runs when all of them return true.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job left out isn't claimed by this process's worker, and its options factory isn't called, but it stays known:
    /// enqueuing it here doesn't warn, and the jobs wait for a process that runs it. A schedule left out isn't
    /// scheduled here, but <see cref="JobsStatus.GetSchedules"/>, <see cref="JobsStatus.GetScheduleHealthAsync"/> and
    /// the CRON health checks still report on it, from the job store, as they do in a process that runs it.
    /// </para>
    /// <para>
    /// The host logs which jobs and schedules were left out, and warns when none of the registered ones run.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// j.AddCronJob&lt;CleanupJob&gt;("0 * * * *")
    ///  .AddJob&lt;GenerateReportJob&gt;()
    ///  .RunJobsWhere((sp, job) => sp.GetRequiredService&lt;IOptions&lt;WorkerOptions&gt;&gt;().Value.Runs(job.JobType));
    /// </code>
    /// </example>
    public FoundatioJobsBuilder RunJobsWhere(Func<IServiceProvider, JobRegistrationInfo, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _registrations.RunFilters.Add(predicate);
        return this;
    }

    /// <summary>
    /// Runs <typeparamref name="TJob"/> in this process when it is enqueued. It implements <see cref="IJobHandler{TArgs}"/>
    /// (enqueued by its arguments), <see cref="IJobHandler"/> (enqueued by its type), or both.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <typeparamref name="TJob"/> implements neither. Register a legacy <see cref="IJob"/> with <see cref="AddLegacyJob{TJob}"/>,
    /// or run it continuously with <c>services.AddJob&lt;TJob&gt;()</c> from Foundatio.Extensions.Hosting.
    /// </exception>
    /// <remarks>
    /// Registering a job again is allowed: options given later replace the defaults of a registration without options,
    /// such as the one <see cref="AddCronJob{TJob}(string, CronJobOptions?)"/> adds, but two different sets of options
    /// for one job throw.
    /// </remarks>
    public FoundatioJobsBuilder AddJob<TJob>(JobTypeOptions? options = null) where TJob : class => AddJob(typeof(TJob), options);

    /// <summary>
    /// Like <see cref="AddJob{TJob}(JobTypeOptions?)"/>, for a job type found at runtime, for example by scanning
    /// assemblies. Register a legacy <see cref="IJob"/> as <c>typeof(LegacyJob&lt;&gt;).MakeGenericType(jobType)</c>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="jobType"/> is not a concrete, closed class that implements <see cref="IJobHandler{TArgs}"/> or <see cref="IJobHandler"/>.
    /// </exception>
    public FoundatioJobsBuilder AddJob(Type jobType, JobTypeOptions? options = null)
    {
        ValidateJobType(jobType);
        bool hasOptions = options is not null;
        options ??= new JobTypeOptions();
        options.Validate();
        return AddRegistrations(jobType, JobRegistration.For(jobType, options, hasOptions, conventions: _registrations.Conventions));
    }

    /// <summary>
    /// Like <see cref="AddJob{TJob}(JobTypeOptions?)"/>, with options created from the app's services when the host
    /// starts, for example from configuration bound with <c>IOptions&lt;T&gt;</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// j.AddJob&lt;GenerateReportJob&gt;(sp => new JobTypeOptions { MaxConcurrency = sp.GetRequiredService&lt;IOptions&lt;ReportSettings&gt;&gt;().Value.Workers });
    /// </code>
    /// </example>
    public FoundatioJobsBuilder AddJob<TJob>(Func<IServiceProvider, JobTypeOptions> options) where TJob : class => AddJob(typeof(TJob), options);

    /// <summary>
    /// Like <see cref="AddJob{TJob}(Func{IServiceProvider, JobTypeOptions})"/>, for a job type found at runtime; see
    /// <see cref="AddJob(Type, JobTypeOptions?)"/>.
    /// </summary>
    public FoundatioJobsBuilder AddJob(Type jobType, Func<IServiceProvider, JobTypeOptions> options)
    {
        ValidateJobType(jobType);
        ArgumentNullException.ThrowIfNull(options);
        return AddRegistrations(jobType, JobRegistration.For(jobType, new JobTypeOptions(), hasOptions: true, options, _registrations.Conventions));
    }

    private static void ValidateJobType(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);
        if (!jobType.IsClass || jobType.ContainsGenericParameters)
            throw new ArgumentException($"{jobType.FullName ?? jobType.Name} must be a class with no open generic parameters.", nameof(jobType));
    }

    private FoundatioJobsBuilder AddRegistrations(Type jobType, IReadOnlyList<JobRegistration> registrations)
    {
        foreach (var registration in registrations)
        {
            if (_registrations.Jobs.TryGetValue(registration.Name, out var existing))
            {
                if (existing.JobType != registration.JobType)
                    throw new ArgumentException($"Job name \"{registration.Name}\" is used by both {JobNaming.GetDisplayName(existing.JobType)} and {JobNaming.GetDisplayName(registration.JobType)}. Give one a unique name with [Job(Name = \"...\")].");

                if (!registration.HasOptions || registration.HasSameOptions(existing))
                    continue;

                if (existing.HasOptions)
                {
                    throw new ArgumentException($"{JobNaming.GetDisplayName(registration.JobType)} is already registered with different JobTypeOptions ({Describe(existing)}, "
                        + $"then {Describe(registration)}). Set its options once, on AddJob or on AddCronJob's CronJobOptions.JobTypeOptions.");
                }
            }

            _registrations.Jobs[registration.Name] = registration;
        }

        // Unless the app registered it, so ValidateOnBuild (on by default in Development) reports a missing dependency
        // when the host is built, not when the job runs.
        Services.TryAddScoped(jobType);
        return this;
    }

    private static string Describe(JobRegistration registration) => registration.OptionsFactory is null ? JobRegistration.Describe(registration.ConfiguredOptions) : "an options factory";

    /// <summary>
    /// Runs a legacy <see cref="IJob"/>, such as a <see cref="JobBase"/>, when it is enqueued, through
    /// <see cref="LegacyJob{TJob}"/>. Enqueue it with <c>EnqueueAsync&lt;LegacyJob&lt;TJob&gt;&gt;()</c> and schedule it with
    /// <c>AddCronJob&lt;LegacyJob&lt;TJob&gt;&gt;(...)</c>. It keeps <typeparamref name="TJob"/>'s job name. A failed run
    /// isn't retried unless <paramref name="options"/> sets a <see cref="JobTypeOptions.RetryPolicy"/>.
    /// </summary>
    public FoundatioJobsBuilder AddLegacyJob<TJob>(JobTypeOptions? options = null) where TJob : class, IJob
    {
        return AddJob<LegacyJob<TJob>>(options);
    }

    /// <summary>
    /// Runs <typeparamref name="TJob"/> on a CRON schedule, once per occurrence across all instances, and registers it
    /// to run in this process. Schedule a legacy <see cref="IJob"/> as <c>AddCronJob&lt;LegacyJob&lt;TJob&gt;&gt;(...)</c>.
    /// </summary>
    /// <param name="cronExpression">Five fields (minute precision) or six (seconds first), for example <c>"0 * * * *"</c> for hourly.</param>
    /// <param name="options">The schedule's time zone, name, overlap, misfire behavior and retention.</param>
    public FoundatioJobsBuilder AddCronJob<TJob>(string cronExpression, CronJobOptions? options = null) where TJob : class, IJobHandler
        => AddCronJob(typeof(TJob), cronExpression, options);

    /// <summary>
    /// Like <see cref="AddCronJob{TJob}(string, CronJobOptions?)"/>, for a job type found at runtime, for example by
    /// scanning assemblies. Schedule a legacy <see cref="IJob"/> as <c>typeof(LegacyJob&lt;&gt;).MakeGenericType(jobType)</c>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="jobType"/> is not a concrete, closed class that implements <see cref="IJobHandler"/>.</exception>
    public FoundatioJobsBuilder AddCronJob(Type jobType, string cronExpression, CronJobOptions? options = null)
    {
        ValidateJobType(jobType);
        if (!typeof(IJobHandler).IsAssignableFrom(jobType))
        {
            throw new ArgumentException(typeof(IJob).IsAssignableFrom(jobType)
                ? $"{jobType.Name} is a legacy IJob. Schedule it as AddCronJob<LegacyJob<{jobType.Name}>>(...), or with typeof(LegacyJob<>).MakeGenericType(jobType)."
                : $"{jobType.FullName} does not implement IJobHandler, so a schedule has no arguments to run it with. Schedule its arguments with AddCronJob(cronExpression, arguments).",
                nameof(jobType));
        }

        options ??= new CronJobOptions();
        AddJob(jobType, options.JobTypeOptions);
        return AddSchedule(JobNaming.GetName(jobType, _registrations.Conventions), cronExpression, null, options);
    }

    /// <summary>
    /// Enqueues the job that takes <paramref name="arguments"/> on a CRON schedule, once per occurrence across all
    /// instances. Register the job itself with <see cref="AddJob{TJob}(JobTypeOptions?)"/> in the process that should run it.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> sets <see cref="CronJobOptions.JobTypeOptions"/>. This overload does not register the
    /// job, so set its options with <see cref="AddJob{TJob}(JobTypeOptions?)"/> in the process that runs it.
    /// </exception>
    public FoundatioJobsBuilder AddCronJob<TArgs>(string cronExpression, TArgs arguments, CronJobOptions? options = null) where TArgs : class
    {
        ArgumentNullException.ThrowIfNull(arguments);
        JobRegistration.ThrowIfJob(arguments, job => $"AddCronJob<{job}>(cronExpression)", nameof(arguments));
        if (options?.JobTypeOptions is not null)
        {
            throw new ArgumentException($"CronJobOptions.JobTypeOptions has no effect on a schedule of {arguments.GetType().Name} arguments, which does not register the job that runs them. "
                + "Set the options with AddJob<TJob>(options) in the process that runs it.", nameof(options));
        }

        if (arguments is IHaveJobKeys keys)
        {
            JobClient.ValidateKey(keys, keys.ConcurrencyKey, nameof(IHaveJobKeys.ConcurrencyKey));
            JobClient.ValidateKey(keys, keys.DeduplicationKey, nameof(IHaveJobKeys.DeduplicationKey));
        }

        return AddSchedule(JobNaming.GetName(arguments.GetType(), _registrations.Conventions), cronExpression, arguments, options ?? new CronJobOptions());
    }

    private FoundatioJobsBuilder AddSchedule(string jobName, string cronExpression, object? arguments, CronJobOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cronExpression);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MisfireThreshold, TimeSpan.Zero, nameof(options.MisfireThreshold));
        if (options.RetainSucceededFor is { } retention)
            ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero, nameof(options.RetainSucceededFor));
        options.JobTypeOptions?.Validate();

        string name = options.Name is { } scheduleName ? Messaging.MessageTypeRegistry.ValidateName(scheduleName, nameof(options.Name)) : jobName;
        CronExpression expression;
        string trimmed = cronExpression.Trim();
        try
        {
            expression = CronExpression.Parse(trimmed, trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
        }
        catch (CronFormatException ex)
        {
            throw new ArgumentException($"\"{cronExpression}\" for schedule {name} is not a valid CRON expression: {ex.Message}", nameof(cronExpression), ex);
        }

        if (_registrations.Schedules.ContainsKey(name))
            throw new ArgumentException($"A schedule named \"{name}\" is already registered. Give it a unique CronJobOptions.Name.", nameof(options));

        _registrations.Schedules.Add(name, new CronSchedule(name, jobName, expression, arguments, options) { ExpressionText = trimmed });
        return this;
    }
}

/// <summary>Marks the store <see cref="FoundatioJobsBuilder.UseInMemory"/> chose: private to the process, so only its own jobs can run what it holds.</summary>
internal sealed class ProcessLocalJobStore;
