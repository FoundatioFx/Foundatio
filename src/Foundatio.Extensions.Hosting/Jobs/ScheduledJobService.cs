using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Caching;
using Foundatio.Extensions.Hosting.Startup;
using Foundatio.Messaging;
using Foundatio.Utility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Extensions.Hosting.Jobs;

public class ScheduledJobService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly JobManager _jobManager;
    private readonly TimeProvider _timeProvider;
    private readonly ICacheClient _cacheClient;
    private readonly ILogger _logger;
    private readonly IMessageBus _messageBus;

    public ScheduledJobService(IServiceProvider serviceProvider, JobManager jobManager)
    {
        _serviceProvider = serviceProvider;
        _jobManager = jobManager;
        _timeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        var loggerFactory = serviceProvider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance;
        var cacheClient = serviceProvider.GetService<ICacheClient>() ?? new InMemoryCacheClient(o => o.LoggerFactory(loggerFactory));
        _cacheClient = new ScopedCacheClient(cacheClient, "jobs");
        _messageBus = serviceProvider.GetService<IMessageBus>() ?? new NullMessageBus();
        _logger = serviceProvider.GetService<ILogger<ScheduledJobService>>() ?? NullLogger<ScheduledJobService>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var startupContext = _serviceProvider.GetService<StartupActionsContext>();
        if (startupContext != null)
        {
            var result = await startupContext.WaitForStartupAsync(stoppingToken).AnyContext();
            if (!result.Success)
            {
                throw new StartupActionsException("Failed to wait for startup actions to complete");
            }
        }

        await _messageBus.SubscribeAsync<JobStateChangedMessage>(s =>
        {
            if (String.IsNullOrEmpty(s.JobName))
            {
                _logger.LogWarning("Received job state change message with no job name, ignoring");
                return Task.CompletedTask;
            }

            var job = _jobManager.GetJob(s.JobName);
            if (job is null)
            {
                _logger.LogWarning("Received job state change for unknown job {JobName}, ignoring", s.JobName);
                return Task.CompletedTask;
            }

            if (String.Equals(s.Id, job.Id, StringComparison.Ordinal))
                return Task.CompletedTask;

            if (!String.IsNullOrEmpty(s.Reason))
                _logger.LogInformation("Received job state change for {JobName} from {Id} ({JobId}) Reason: {Reason}", s.JobName, s.Id, job.Id, s.Reason);
            else
                _logger.LogDebug("Received job state change for {JobName} from {Id} ({JobId})", s.JobName, s.Id, job.Id);

            // skip update to prevent infinite loop
            job.SkipUpdate = true;
            job.ApplyState(s);
            job.SkipUpdate = false;

            return Task.CompletedTask;
        }, cancellationToken: stoppingToken);

        if (_jobManager.Options.RunJobs)
        {
            await _messageBus.SubscribeAsync<RunJobRequestedMessage>(async request =>
            {
                var job = String.IsNullOrEmpty(request.JobName) ? null : _jobManager.GetJob(request.JobName);
                if (job is null)
                {
                    _logger.LogWarning("Received run request for unknown job {JobName}, ignoring", request.JobName);
                    return;
                }

                if (String.IsNullOrEmpty(request.RequestId))
                {
                    _logger.LogWarning("Received run request for {JobName} with no request id, ignoring", request.JobName);
                    return;
                }

                // every process that runs jobs gets the request, so the first to claim it runs a distributed job and the rest skip it
                if (job.Options.IsDistributed && !await _cacheClient.AddAsync($"{job.CacheKey}:run-request:{request.RequestId}", true, TimeSpan.FromHours(1)).AnyContext())
                {
                    _logger.LogDebug("Run request {RequestId} for {JobName} claimed by another instance, skipping", request.RequestId, request.JobName);
                    return;
                }

                await job.StartAsync(true, stoppingToken).AnyContext();
            }, cancellationToken: stoppingToken).AnyContext();
        }
        else
        {
            _logger.LogInformation("Job scheduler is observing jobs only, they run on processes with RunJobs enabled");
        }

        try
        {
            _logger.LogDebug("Applying initial distributed job states...");
            var distributedJobs = _jobManager.Jobs.Where(j => j.Options.IsDistributed).ToDictionary(j => j.CacheKey + ":state", j => j);
            var distributedJobStates = await _cacheClient.GetAllAsync<JobInstanceState>(distributedJobs.Keys).AnyContext();

            foreach (var distributedJob in distributedJobs)
            {
                var job = distributedJob.Value;

                if (!distributedJobStates.TryGetValue(distributedJob.Key, out var jobState) || !jobState.HasValue)
                    continue;

                _logger.LogDebug("Applying distributed state for job {JobName} ({JobId})", distributedJob.Value.Options.Name, job.Id);

                if (!String.Equals(job.Options.CronSchedule, jobState.Value.Schedule, StringComparison.Ordinal))
                {
                    _logger.LogInformation("Cron schedule changed for job {JobName} from {OldCronSchedule} to {NewCronSchedule} ({JobId})",
                        job.Options.Name, jobState.Value.Schedule, job.Options.CronSchedule, job.Id);

                    // if cron schedule is different from distributed state, set it explicitly
                    job.ApplyState(jobState.Value, job.Options.CronSchedule);
                    await job.UpdateDistributedStateAsync(true, "Cron schedule changed").AnyContext();
                }
                else
                {
                    job.ApplyState(jobState.Value);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying initial distributed job states: {Message}", ex.Message);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            using (FoundatioDiagnostics.ActivitySource.StartActivity("Job Scheduler"))
            {
                try
                {
                    var jobNextRuns = _jobManager.Jobs.ToDictionary(j => j.CacheKey + ":nextrun", j => j);
                    var jobNextRunTimes = await _cacheClient.GetAllAsync<DateTime>(jobNextRuns.Keys).AnyContext();

                    foreach ((string nextRunKey, ScheduledJobInstance job) in jobNextRuns)
                    {
                        if (jobNextRunTimes.TryGetValue(nextRunKey, out var nextRunTime) && nextRunTime.HasValue)
                        {
                            if (!nextRunTime.IsNull)
                                job.NextRun = DateTime.SpecifyKind(nextRunTime.Value, DateTimeKind.Utc);
                            else
                                job.NextRun = null;
                        }

                        job.NextRun ??= job.GetNextScheduledRun();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error retrieving job next run times: {Message}", ex.Message);
                }
            }

            if (_jobManager.Options.RunJobs)
            {
                foreach (var jobToRun in _jobManager.Jobs.Where(j => j.ShouldRun()))
                {
                    await jobToRun.StartAsync(stoppingToken).AnyContext();
                }
            }

            await Task.Delay(GetDelayUntilNextCheck(), _timeProvider, stoppingToken).AnyContext();
        }
    }

    /// <summary>
    /// Gets how long the scheduler loop should wait before it checks the job schedules again.
    /// </summary>
    /// <returns>
    /// The shortest time until any job's next run, capped at one minute so schedule changes are still noticed.
    /// A job that is already due but was not started by this process (another instance is still running it)
    /// counts as due at its next scheduled occurrence instead of immediately, so the loop does not poll the cache.
    /// A process that does not run jobs always gets the one minute cap, because it never starts a due job.
    /// All times are UTC, the cron time zone only decides how the schedule fields are read.
    /// </returns>
    private TimeSpan GetDelayUntilNextCheck()
    {
        // check at least once a minute so schedule changes are still noticed
        var delay = TimeSpan.FromMinutes(1);

        // an observer never starts jobs, so waking early for a due job would only poll the cache
        if (!_jobManager.Options.RunJobs)
            return delay;

        var utcNow = _timeProvider.GetUtcNowDateTime(false);
        foreach (var job in _jobManager.Jobs)
        {
            if (!job.NextRun.HasValue)
                continue;

            var delayUntilNextRun = job.NextRun.Value - utcNow;
            if (delayUntilNextRun <= TimeSpan.Zero)
            {
                // past due but not started here (another instance holds the lock or it is still running), check again at the next occurrence
                var nextOccurrence = job.GetNextOccurrenceAfter(utcNow);
                delayUntilNextRun = nextOccurrence.HasValue ? nextOccurrence.Value - utcNow : delay;
            }

            if (delayUntilNextRun < delay)
                delay = delayUntilNextRun;
        }

        return delay;
    }
}
