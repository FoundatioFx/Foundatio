using System;
using System.Collections.Generic;
using System.Linq;
using Foundatio;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Monitoring;
using Foundatio.Testing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers Foundatio durable jobs.</summary>
public static class JobsServiceCollectionExtensions
{
    /// <summary>
    /// Adds Foundatio jobs: <see cref="IJobClient"/> for enqueuing and tracking, plus any job types and CRON schedules
    /// you register. The worker and scheduler start with the host. Call as many times as you like; registrations accumulate.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddFoundatioJobs(j => j
    ///     .UseInMemory()
    ///     .AddJob&lt;GenerateReportJob&gt;()
    ///     .AddCronJob&lt;CleanupJob&gt;("0 * * * *"));
    /// </code>
    /// </example>
    public static IServiceCollection AddFoundatioJobs(this IServiceCollection services, Action<FoundatioJobsBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var registrations = services.FirstOrDefault(d => d.ServiceType == typeof(JobsRegistrations))?.ImplementationInstance as JobsRegistrations;
        if (registrations is null)
        {
            registrations = new JobsRegistrations();
            services.AddSingleton(registrations);
            services.AddOptions();
            services.TryAddSingleton(WorkTracker.Create);
            services.TryAddSingleton(sp => CreateRuntime(sp, registrations));
            services.TryAddSingleton(sp => new JobClient(sp.GetRequiredService<JobsRuntime>()));
            OutgoingMiddlewareRegistrations.GetOrAdd(services);

            // Created for each resolution when there is outgoing middleware, so it runs in the scope the client was resolved from.
            services.TryAddTransient<IJobClient>(sp =>
            {
                var client = sp.GetRequiredService<JobClient>();
                var outgoing = sp.GetRequiredService<OutgoingPipeline>();
                return outgoing.IsEmpty ? client : new OutgoingJobClient(client, outgoing, outgoing.ScopeOf(sp));
            });
            services.TryAddSingleton(sp => new JobsStatus(sp.GetRequiredService<JobsRuntime>()));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, JobsHostedService>());
        }

        configure?.Invoke(new FoundatioJobsBuilder(services, registrations));
        return services;
    }

    private static JobsRuntime CreateRuntime(IServiceProvider services, JobsRegistrations registrations)
    {
        var options = services.GetRequiredService<IOptions<JobWorkerOptions>>().Value;
        options.Validate();

        var store = services.GetService<TestHarnessRegistration>()?.Store
            ?? services.GetService<IJobStore>()
            ?? throw new InvalidOperationException("No job store is configured. Inside AddFoundatioJobs, call UseInMemory(), UseRedis() from Foundatio.Redis, UseSqlServer() from Foundatio.SqlServer, or UseStore().");

        var (jobs, schedules) = SelectRun(services, registrations);
        foreach (var job in jobs.Values)
        {
            job.Resolve(services, options.TestRetryDelay);
            job.UseMiddleware(registrations.Middleware);
        }

        var loggerFactory = RuntimeDefaults.GetLoggerFactory(services);
        if (jobs.Count > 0)
        {
            var logger = loggerFactory.CreateLogger<JobsRuntime>();
            foreach (var schedule in schedules.Values.Where(s => !registrations.Jobs.ContainsKey(s.JobName)))
            {
                logger.LogWarning("CRON schedule {Schedule} enqueues job {JobName}, which no job registered in this process runs. Its occurrences wait until a process "
                    + "that registers it with AddJob runs them; if this process should, register the job here", schedule.Name, schedule.JobName);
            }
        }

        return new JobsRuntime(store, options, registrations,
            RuntimeDefaults.GetSerializer(options.Serializer, services),
            services.GetRequiredService<IServiceScopeFactory>(),
            loggerFactory,
            RuntimeDefaults.GetTimeProvider(options.TimeProvider, services))
        {
            Jobs = jobs,
            Schedules = schedules,
            Observer = services.GetService<IJobsObserver>(),
            Tracker = services.GetRequiredService<WorkTracker>(),
            StoreIsProcessLocal = services.GetService<TestHarnessRegistration>() is null && services.GetService<ProcessLocalJobStore>() is not null
        };
    }

    /// <summary>The registered jobs and schedules every <see cref="FoundatioJobsBuilder.RunJobsWhere"/> predicate allows to run in this process.</summary>
    private static (IReadOnlyDictionary<string, JobRegistration> Jobs, IReadOnlyDictionary<string, CronSchedule> Schedules) SelectRun(IServiceProvider services, JobsRegistrations registrations)
    {
        var filters = registrations.RunFilters;
        if (filters.Count == 0)
            return (registrations.Jobs, registrations.Schedules);

        var jobs = registrations.Jobs
            .Where(j => filters.All(runs => runs(services, new JobRegistrationInfo(j.Key, JobNaming.GetNamedType(j.Value.JobType), j.Value.ArgumentsType, null))))
            .ToDictionary(StringComparer.Ordinal);

        var schedules = registrations.Schedules
            .Where(s =>
            {
                var job = registrations.Jobs.GetValueOrDefault(s.Value.JobName);
                var info = new JobRegistrationInfo(s.Value.JobName, job is null ? null : JobNaming.GetNamedType(job.JobType), s.Value.Arguments?.GetType() ?? job?.ArgumentsType, s.Key);
                return filters.All(runs => runs(services, info));
            })
            .ToDictionary(StringComparer.Ordinal);

        return (jobs, schedules);
    }
}
