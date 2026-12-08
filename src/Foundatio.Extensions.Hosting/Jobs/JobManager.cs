using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Caching;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Utility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foundatio.Extensions.Hosting.Jobs;

public interface IJobManager
{
    void AddOrUpdate<TJob>(Action<ScheduledJobOptionsBuilder>? configure = null) where TJob : class, IJob;
    void AddOrUpdate(string jobName, Action<ScheduledJobOptionsBuilder>? configure = null);
    void Update<TJob>(Action<ScheduledJobOptionsBuilder>? configure = null);
    void Update(string jobName, Action<ScheduledJobOptionsBuilder>? configure = null);
    void Remove<TJob>() where TJob : class, IJob;
    void Remove(string jobName);
    JobStatus[] GetJobStatus(bool runningOnly = false, bool includeHistory = true);
    JobStatus GetJobStatus(string jobName, bool includeHistory = true);
    Task RunJobAsync<TJob>(CancellationToken cancellationToken = default) where TJob : class, IJob;
    Task RunJobAsync(string jobName, CancellationToken cancellationToken = default);
    Task ReleaseLockAsync(string jobName);
}

public class JobManager : IJobManager
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ICacheClient _cacheClient;
    private readonly JobSchedulerOptions _options;
    private readonly List<ScheduledJobInstance> _jobs = [];
    private ScheduledJobInstance[] _jobsArray;
    private readonly System.Threading.Lock _lock = new();

    public JobManager(IServiceProvider serviceProvider, ILoggerFactory loggerFactory)
    {
        _serviceProvider = serviceProvider;
        _loggerFactory = loggerFactory;
        var cacheClient = serviceProvider.GetService<ICacheClient>();
        bool hasCacheClient = cacheClient is not null;
        _cacheClient = cacheClient ?? new InMemoryCacheClient(o => o.LoggerFactory(loggerFactory));
        _options = serviceProvider.GetService<IOptions<JobSchedulerOptions>>()?.Value ?? new JobSchedulerOptions();
        _jobs.AddRange(serviceProvider.GetServices<ScheduledJobRegistration>().Select(j => new ScheduledJobInstance(j.Options, serviceProvider, _cacheClient, loggerFactory)));
        _jobsArray = _jobs.ToArray();
        if (_jobs.Any(j => j.Options.IsDistributed && !hasCacheClient))
            throw new ArgumentException("A distributed cache client is required to run distributed jobs.");
    }

    public void AddOrUpdate<TJob>(Action<ScheduledJobOptionsBuilder>? configure = null) where TJob : class, IJob
    {
        string jobName = JobOptions.GetDefaultJobName(typeof(TJob));
        lock (_lock)
        {
            var job = GetJob(jobName);
            if (job == null)
            {
                var options = new ScheduledJobOptions
                {
                    Name = jobName,
                    JobFactory = sp => sp.GetRequiredService<TJob>()
                };
                var builder = new ScheduledJobOptionsBuilder(options);
                configure?.Invoke(builder);
                _jobs.Add(new ScheduledJobInstance(options, _serviceProvider, _cacheClient, _loggerFactory));
                _jobsArray = _jobs.ToArray();
            }
            else
            {
                var builder = new ScheduledJobOptionsBuilder(job.Options);
                configure?.Invoke(builder);
            }
        }
    }

    public void AddOrUpdate(string jobName, Action<ScheduledJobOptionsBuilder>? configure = null)
    {
        lock (_lock)
        {
            var job = GetJob(jobName);
            if (job == null)
            {
                var options = new ScheduledJobOptions
                {
                    Name = jobName,
                };
                var builder = new ScheduledJobOptionsBuilder(options);
                configure?.Invoke(builder);
                _jobs.Add(new ScheduledJobInstance(options, _serviceProvider, _cacheClient, _loggerFactory));
                _jobsArray = _jobs.ToArray();
            }
            else
            {
                var builder = new ScheduledJobOptionsBuilder(job.Options);
                configure?.Invoke(builder);
            }
        }
    }

    public void Update<TJob>(Action<ScheduledJobOptionsBuilder>? configure = null)
    {
        string jobName = JobOptions.GetDefaultJobName(typeof(TJob));
        lock (_lock)
        {
            var job = GetJob(jobName);
            if (job == null)
                throw new ArgumentException("Job not found.", nameof(jobName));

            var builder = new ScheduledJobOptionsBuilder(job.Options);
            configure?.Invoke(builder);
        }
    }

    public void Update(string jobName, Action<ScheduledJobOptionsBuilder>? configure = null)
    {
        lock (_lock)
        {
            var job = GetJob(jobName);
            if (job == null)
                throw new ArgumentException("Job not found.", nameof(jobName));

            var builder = new ScheduledJobOptionsBuilder(job.Options);
            configure?.Invoke(builder);
        }
    }

    public void Remove<TJob>() where TJob : class, IJob
    {
        string jobName = JobOptions.GetDefaultJobName(typeof(TJob));
        lock (_lock)
        {
            var job = GetJob(jobName);
            if (job == null)
                return;

            _jobs.Remove(job);
            _jobsArray = _jobs.ToArray();
        }
    }

    public void Remove(string jobName)
    {
        lock (_lock)
        {
            var job = GetJob(jobName);
            if (job == null)
                return;

            _jobs.Remove(job);
            _jobsArray = _jobs.ToArray();
        }
    }

    public JobStatus[] GetJobStatus(bool runningOnly = false, bool includeHistory = true)
    {
        if (runningOnly)
            return Jobs.Where(j => j.Running).Select(j => new JobStatus
            {
                Name = j.Options.Name,
                Description = j.Options.Description,
                Schedule = j.Options.CronSchedule,
                Running = j.Running,
                Enabled = j.Options.IsEnabled,
                Distributed = j.Options.IsDistributed,
                LastRun = j.LastRun,
                NextRun = j.NextRun,
                LastSuccess = j.LastSuccess,
                History = includeHistory ? j.History ?? [] : null
            }).ToArray();

        return Jobs.Select(j => new JobStatus
        {
            Name = j.Options.Name,
            Description = j.Options.Description,
            Schedule = j.Options.CronSchedule,
            Running = j.Running,
            Enabled = j.Options.IsEnabled,
            Distributed = j.Options.IsDistributed,
            LastRun = j.LastRun,
            NextRun = j.NextRun,
            LastSuccess = j.LastSuccess,
            History = includeHistory ? j.History ?? [] : null
        }).ToArray();
    }

    public JobStatus GetJobStatus(string jobName, bool includeHistory = true) =>
        GetJobStatus(includeHistory: includeHistory).FirstOrDefault(j => String.Equals(j.Name, jobName, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Job not found.", nameof(jobName));

    public async Task RunJobAsync<TJob>(CancellationToken cancellationToken = default) where TJob : class, IJob
    {
        string jobName = JobOptions.GetDefaultJobName(typeof(TJob));
        await RunJobAsync(jobName, cancellationToken).AnyContext();
    }

    public async Task RunJobAsync(string jobName, CancellationToken cancellationToken = default)
    {
        var job = GetJob(jobName);
        if (job == null)
            throw new ArgumentException("Job not found.", nameof(jobName));

        if (_options.RunJobs)
        {
            await job.StartAsync(true, cancellationToken).AnyContext();
            return;
        }

        var messageBus = _serviceProvider.GetService<IMessageBus>()
            ?? throw new InvalidOperationException("A message bus is required to run a job from a process that doesn't run jobs.");

        await messageBus.PublishAsync(new RunJobRequestedMessage { JobName = job.Options.Name, RequestId = Guid.NewGuid().ToString("N") }, cancellationToken: cancellationToken).AnyContext();
    }

    public async Task ReleaseLockAsync(string jobName)
    {
        var job = GetJob(jobName);
        if (job == null)
            throw new ArgumentException("Job not found.", nameof(jobName));

        await job.ReleaseLockAsync().AnyContext();
    }

    internal ScheduledJobInstance? GetJob(string jobName)
    {
        return Jobs.FirstOrDefault(j => String.Equals(j.Options.Name, jobName, StringComparison.OrdinalIgnoreCase));
    }

    internal ScheduledJobInstance[] Jobs => _jobsArray;

    internal JobSchedulerOptions Options => _options;
}

public class JobStatus
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool Running { get; set; }
    public bool Enabled { get; set; }
    public bool Distributed { get; set; }
    public string? Schedule { get; set; }
    public DateTime? LastRun { get; set; }
    public DateTime? LastSuccess { get; set; }
    public DateTime? NextRun { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JobRunResult>? History { get; set; }
}
