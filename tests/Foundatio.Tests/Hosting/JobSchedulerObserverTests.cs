using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Caching;
using Foundatio.Extensions.Hosting.Jobs;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Resilience;
using Foundatio.Serializer;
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
    public async Task RunJobAsync_FromObserver_RunsOnceOnRunnerAndObserverSeesState()
    {
        // Arrange
        using var cache = CreateCache();
        using var messageBus = CreateMessageBus();
        var runs = new ConcurrentQueue<string>();

        using var firstRunner = CreateHost("runner-1", runJobs: true, cache, messageBus, runs);
        using var secondRunner = CreateHost("runner-2", runJobs: true, cache, messageBus, runs);
        using var observer = CreateHost("observer", runJobs: false, cache, messageBus, runs);
        var hosts = new[] { firstRunner, secondRunner, observer };
        await StartHostsAsync(hosts);

        var observerJobs = observer.Services.GetRequiredService<IJobManager>();
        string jobName = JobOptions.GetDefaultJobName(typeof(RecordingJob));

        // Act
        await observerJobs.RunJobAsync<RecordingJob>(TestCancellationToken);
        await WaitUntilAsync(() => observerJobs.GetJobStatus(jobName) is { LastRun: not null, Running: false });
        await Task.Delay(TimeSpan.FromMilliseconds(250), TestCancellationToken);

        // Assert
        var ran = Assert.Single(runs);
        Assert.StartsWith("runner-", ran);
        Assert.Contains(observerJobs.GetJobStatus(jobName).History!, r => r.Manual == true && r.Success);
        Assert.DoesNotContain(Log.LogEntries, e => e.LogLevel >= LogLevel.Warning);

        foreach (var host in hosts)
            await host.StopAsync(TestCancellationToken);
    }

    [Fact]
    public async Task RunJobAsync_ObserverWithoutMessageBus_ThrowsInvalidOperationException()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        using var cache = CreateCache();
        services.AddSingleton<ICacheClient>(cache);
        services.AddSingleton(new HostName("observer"));
        services.AddSingleton(new ConcurrentQueue<string>());
        services.AddJobScheduler(o => o.RunJobs = false);
        services.AddDistributedCronJob<RecordingJob>(Cron.Never());
        await using var provider = services.BuildServiceProvider();

        var jobs = provider.GetRequiredService<IJobManager>();

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.RunJobAsync<RecordingJob>(TestCancellationToken));
    }

    [Fact]
    public async Task RunJobRequestedMessage_DeliveredAgainAfterRunCompletes_DoesNotRunAgain()
    {
        // Arrange
        using var cache = CreateCache();
        using var messageBus = CreateMessageBus();
        var runs = new ConcurrentQueue<string>();

        using var runner = CreateHost("runner", runJobs: true, cache, messageBus, runs);
        await StartHostsAsync([runner]);

        var runnerJobs = runner.Services.GetRequiredService<IJobManager>();
        string jobName = JobOptions.GetDefaultJobName(typeof(RecordingJob));
        var request = new RunJobRequestedMessage { JobName = jobName, RequestId = "request-1" };

        await messageBus.PublishAsync(request, cancellationToken: TestCancellationToken);
        await WaitUntilAsync(() => runs.Count == 1 && runnerJobs.GetJobStatus(jobName) is { LastRun: not null, Running: false });

        // Act
        await messageBus.PublishAsync(request, cancellationToken: TestCancellationToken);
        await WaitUntilAsync(() => runs.Count > 1 || Log.LogEntries.Any(e => e.Message.Contains("claimed by another instance", StringComparison.Ordinal)));

        // Assert
        Assert.Single(runs);

        await runner.StopAsync(TestCancellationToken);
    }

    private InMemoryCacheClient CreateCache() => new(CreateOptions<InMemoryCacheClientOptions>());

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

    private InMemoryMessageBus CreateMessageBus() => new(CreateOptions<InMemoryMessageBusOptions>());

    private TOptions CreateOptions<TOptions>() where TOptions : SharedOptions, new() => new()
    {
        LoggerFactory = Log,
        Serializer = DefaultSerializer.Instance,
        ResiliencePolicyProvider = DefaultResiliencePolicyProvider.Instance
    };

    private async Task StartHostsAsync(IHost[] hosts)
    {
        foreach (var host in hosts)
            await host.StartAsync(TestCancellationToken);

        await WaitUntilAsync(() => Log.LogEntries.Count(e => e.Message.StartsWith("Applying initial distributed job states", StringComparison.Ordinal)) == hosts.Length);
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
