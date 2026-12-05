using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Testing;
using Foundatio.Xunit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.SqlServer.Tests;

/// <summary>Sends, publishes and enqueues through the app's clients in a <see cref="SqlServerTransactionScope"/>.</summary>
public class SqlServerTransactionScopeTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    private string _connectionString = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Assert.SkipWhen(SqlServerTestDatabase.ConfiguredConnectionString is null, "SqlServerConnectionString is not configured.");
        _connectionString = await SqlServerTestDatabase.GetAsync();
    }

    [Fact]
    public async Task Begin_SendsPublishesAndEnqueuesOnlyWhenItCommits()
    {
        // Arrange
        string prefix = "scope" + Guid.NewGuid().ToString("N")[..6];
        var handled = new ConcurrentBag<string>();
        await using var app = await StartAsync(m => m.UseSqlServer(_connectionString, new SqlServerMessageTransportOptions { MaxPollInterval = TimeSpan.FromSeconds(5) })
            .MapMessage<ScopeCommand>(prefix + ".commands")
            .MapMessage<ScopeEvent>(prefix + ".events")
            .AddConsumer<ScopeCommand>((c, _, _) => Record(handled, "command", c.Value))
            .AddSubscriber<ScopeEvent>((e, _, _) => Record(handled, "event", e.Value)),
            j => j.UseSqlServer(_connectionString));
        await using var connection = await OpenAsync();
        await Task.Delay(500, TestCancellationToken);

        // Act
        JobHandle committedJob, rolledBackJob;
        await using (var transaction = SqlServerTransactionScope.Begin(connection))
        {
            await app.Messages.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
            await app.Messages.PublishAsync(new ScopeEvent(1), cancellationToken: TestCancellationToken);
            committedJob = await app.Jobs.EnqueueAsync(new ScopeJob(1), new EnqueueOptions { RunAt = DateTimeOffset.UtcNow.AddHours(1) }, TestCancellationToken);
            await Task.Delay(200, TestCancellationToken);
            Assert.Empty(handled);
            await transaction.CommitAsync(TestCancellationToken);
        }

        var committedAt = Stopwatch.StartNew();
        await WaitForAsync(() => handled.Count == 2);
        var deliveredAfter = committedAt.Elapsed;

        await using (SqlServerTransactionScope.Begin(connection))
        {
            await app.Messages.SendAsync(new ScopeCommand(2), cancellationToken: TestCancellationToken);
            await app.Messages.PublishAsync(new ScopeEvent(2), cancellationToken: TestCancellationToken);
            rolledBackJob = await app.Jobs.EnqueueAsync(new ScopeJob(2), new EnqueueOptions { RunAt = DateTimeOffset.UtcNow.AddHours(1) }, TestCancellationToken);
        }

        await app.Messages.SendAsync(new ScopeCommand(3), cancellationToken: TestCancellationToken);
        await WaitForAsync(() => handled.Count == 3);

        // Assert: the commit woke the receivers, which would otherwise have waited out their 5 second poll.
        Assert.Equal(["command:1", "command:3", "event:1"], handled.Order());
        Assert.True(deliveredAfter < TimeSpan.FromSeconds(3), $"Delivered {deliveredAfter} after the commit.");
        Assert.NotNull(await committedJob.GetAsync(TestCancellationToken));
        Assert.Null(await rolledBackJob.GetAsync(TestCancellationToken));
    }

    /// <summary>
    /// Topics on the in-memory transport (ForTopics) can't be written in the transaction, so their publishes wait for
    /// the commit, and are dropped on a rollback, as the sends on SQL Server are. Another transport would throw.
    /// </summary>
    [Fact]
    public async Task Publish_OnInMemoryTopics_WaitsForTheCommit()
    {
        // Arrange
        string prefix = "scope" + Guid.NewGuid().ToString("N")[..6];
        var handled = new ConcurrentBag<string>();
        await using var app = await StartAsync(m => m.UseSqlServer(_connectionString).ForTopics(t => t.UseInMemory())
            .MapMessage<ScopeCommand>(prefix + ".commands")
            .MapMessage<ScopeEvent>(prefix + ".events")
            .AddConsumer<ScopeCommand>((c, _, _) => Record(handled, "command", c.Value))
            .AddSubscriber<ScopeEvent>((e, _, _) => Record(handled, "event", e.Value)));
        await using var connection = await OpenAsync();

        // Act
        await using (SqlServerTransactionScope.Begin(connection))
        {
            await app.Messages.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
            await app.Messages.PublishAsync(new ScopeEvent(1), cancellationToken: TestCancellationToken);
        }

        await using (var transaction = SqlServerTransactionScope.Begin(connection))
        {
            await app.Messages.SendAsync(new ScopeCommand(2), cancellationToken: TestCancellationToken);
            await app.Messages.PublishAsync(new ScopeEvent(2), cancellationToken: TestCancellationToken);
            await transaction.CommitAsync(TestCancellationToken);
        }

        // Assert
        await WaitForAsync(() => handled.Count == 2);
        await Task.Delay(300, TestCancellationToken);
        Assert.Equal(["command:2", "event:2"], handled.Order());
    }

    [Fact]
    public async Task Enqueue_OnAnotherJobStore_InAScopeOverYourOwnTransaction_Throws()
    {
        await using var app = await StartAsync(m => m.UseSqlServer(_connectionString), j => j.UseInMemory());
        await using var connection = await OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken);

        using (new SqlServerTransactionScope(transaction))
        {
            await app.Messages.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => app.Jobs.EnqueueAsync(new ScopeJob(1), cancellationToken: TestCancellationToken));
            Assert.Contains("in-memory job store", ex.Message);
        }

        await transaction.RollbackAsync(TestCancellationToken);
    }

    [Fact]
    public async Task Begin_UnderTheTestHarness_HoldsSendsUntilTheCommit()
    {
        // Arrange: the app runs on SQL Server; the harness swaps in its in-memory transport and job store.
        int handled = 0;
        await using var app = await StartAsync(m => m.UseSqlServer(_connectionString).AddConsumer<ScopeCommand>((_, _, _) =>
        {
            Interlocked.Increment(ref handled);
            return Task.CompletedTask;
        }), j => j.UseSqlServer(_connectionString), s => s.AddFoundatioTestHarness());
        var harness = app.Services.GetRequiredService<FoundatioTestHarness>();
        var messages = app.Messages;
        await using var connection = await OpenAsync();

        // Act
        await using (var transaction = SqlServerTransactionScope.Begin(connection))
        {
            await messages.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
            await transaction.CommitAsync(TestCancellationToken);
        }

        await using (SqlServerTransactionScope.Begin(connection))
            await messages.SendAsync(new ScopeCommand(2), cancellationToken: TestCancellationToken);

        await harness.WaitForIdleAsync(cancellationToken: TestCancellationToken);

        // Assert
        Assert.Equal(new ScopeCommand(1), Assert.Single(harness.Sent<ScopeCommand>()));
        Assert.Equal(1, handled);
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(TestCancellationToken);
        return connection;
    }

    private async Task<App> StartAsync(Action<FoundatioMessagingBuilder> messaging, Action<FoundatioJobsBuilder>? jobs = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddFoundatioMessaging(m => messaging(m.UseServiceName("scope-tests")));
        services.AddFoundatioJobs(j => (jobs ?? (b => b.UseInMemory()))(j));
        configureServices?.Invoke(services);
        var provider = services.BuildServiceProvider();
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        foreach (var hostedService in hostedServices)
            await hostedService.StartAsync(TestCancellationToken);

        return new App(provider, hostedServices);
    }

    private static Task Record(ConcurrentBag<string> handled, string kind, int value)
    {
        handled.Add($"{kind}:{value}");
        return Task.CompletedTask;
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The condition was not met within 20 seconds.");
            await Task.Delay(20, TestCancellationToken);
        }
    }

    public sealed record ScopeCommand(int Value);

    public sealed record ScopeEvent(int Value);

    public sealed record ScopeJob(int Value);

    private sealed class App(ServiceProvider services, System.Collections.Generic.IReadOnlyList<IHostedService> hostedServices) : IAsyncDisposable
    {
        public IServiceProvider Services => services;

        public IMessageClient Messages => services.GetRequiredService<IMessageClient>();

        public IJobClient Jobs => services.GetRequiredService<IJobClient>();

        public async ValueTask DisposeAsync()
        {
            foreach (var hostedService in hostedServices.Reverse())
                await hostedService.StopAsync(CancellationToken.None);

            await services.DisposeAsync();
        }
    }
}
