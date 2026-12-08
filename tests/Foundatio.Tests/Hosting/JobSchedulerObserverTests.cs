using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Caching;
using Foundatio.Extensions.Hosting.Jobs;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Hosting;

public class JobSchedulerObserverTests : TestWithLoggingBase
{
    public JobSchedulerObserverTests(ITestOutputHelper output) : base(output)
    {
        Log.SetLogLevel<ScheduledJobService>(LogLevel.Debug);
    }

    [Fact]
    public async Task ObserverForwardsManualRunsToRunnersAndSeesTheirState()
    {
        using var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        using var messageBus = new InMemoryMessageBus(o => o.LoggerFactory(Log));
        var runs = new ConcurrentQueue<string>();

        using var firstRunner = CreateHost("runner-1", runJobs: true, cache, messageBus, runs);
        using var secondRunner = CreateHost("runner-2", runJobs: true, cache, messageBus, runs);
        using var observer = CreateHost("observer", runJobs: false, cache, messageBus, runs);
        var hosts = new[] { firstRunner, secondRunner, observer };
        foreach (var host in hosts)
            await host.StartAsync(TestCancellationToken);

        await WaitUntilAsync(() => Log.LogEntries.Count(e => e.Message.StartsWith("Applying initial distributed job states", StringComparison.Ordinal)) == hosts.Length);

        var observerJobs = observer.Services.GetRequiredService<IJobManager>();
        await observerJobs.RunJobAsync<RecordingJob>(TestCancellationToken);

        string jobName = JobOptions.GetDefaultJobName(typeof(RecordingJob));
        await WaitUntilAsync(() => observerJobs.GetJobStatus(jobName) is { LastRun: not null, Running: false });
        await Task.Delay(TimeSpan.FromMilliseconds(250), TestCancellationToken);

        var ran = Assert.Single(runs);
        Assert.StartsWith("runner-", ran);
        Assert.Contains(observerJobs.GetJobStatus(jobName).History!, r => r.Manual == true && r.Success);
        Assert.DoesNotContain(Log.LogEntries, e => e.LogLevel >= LogLevel.Warning);

        foreach (var host in hosts)
            await host.StopAsync(TestCancellationToken);
    }

    [Fact]
    public async Task ObserverWithoutMessageBusCannotRunJobs()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton<ICacheClient>(new InMemoryCacheClient(o => o.LoggerFactory(Log)));
        services.AddSingleton(new HostName("observer"));
        services.AddSingleton(new ConcurrentQueue<string>());
        services.AddJobScheduler(o => o.RunJobs = false);
        services.AddDistributedCronJob<RecordingJob>(Cron.Never());
        await using var provider = services.BuildServiceProvider();

        var jobs = provider.GetRequiredService<IJobManager>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.RunJobAsync<RecordingJob>(TestCancellationToken));
    }

    private IHost CreateHost(string name, bool runJobs, ICacheClient cache, IMessageBus messageBus, ConcurrentQueue<string> runs)
    {
        return new HostBuilder()
            .ConfigureServices(s =>
            {
                s.AddSingleton<ILoggerFactory>(Log);
                s.AddSingleton(cache);
                s.AddSingleton(messageBus);
                s.AddSingleton(new HostName(name));
                s.AddSingleton(runs);
                s.AddJobScheduler(o => o.RunJobs = runJobs);
                s.AddDistributedCronJob<RecordingJob>(Cron.Never());
            })
            .Build();
    }

    private async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        while (!condition())
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
    }

    private sealed record HostName(string Name);

    private sealed class RecordingJob(HostName host, ConcurrentQueue<string> runs) : IJob
    {
        public Task<JobResult> RunAsync(CancellationToken cancellationToken = default)
        {
            runs.Enqueue(host.Name);
            return Task.FromResult(JobResult.Success);
        }
    }
}
