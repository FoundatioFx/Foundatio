using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Testing;
using Foundatio.Tests.Messaging;
using Foundatio.Utility;
using Foundatio.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.EntityFrameworkCore.Tests.Outbox;

public class OutboxRegistrationTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    [Fact]
    public async Task StartAsync_WithAnUnsupportedProvider_FailsTheHost()
    {
        using var host = BuildHost(s => s.AddDbContext<TestDbContext>(o => o.UseInMemoryDatabase("outbox")), m => m.UseInMemory().UseOutbox<TestDbContext>());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestCancellationToken));
        Assert.Contains("SQL Server, PostgreSQL (Npgsql) and SQLite", ex.Message);
        Assert.Contains("Microsoft.EntityFrameworkCore.InMemory", ex.Message);
    }

    [Fact]
    public async Task StartAsync_WhenTheModelDoesNotMapTheOutbox_FailsTheHost()
    {
        using var host = BuildHost(s => s.AddDbContext<UnmappedDbContext>(o => o.UseSqlite("Data Source=:memory:")), m => m.UseInMemory().UseOutbox<UnmappedDbContext>());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestCancellationToken));
        Assert.Contains("modelBuilder.AddFoundatioOutbox()", ex.Message);
    }

    [Fact]
    public void Begin_AContextThatDoesNotMapTheOutbox_Throws()
    {
        using var host = BuildHost(s => s.AddDbContext<TestDbContext>(o => o.UseSqlite("Data Source=:memory:")).AddDbContext<UnmappedDbContext>(o => o.UseSqlite("Data Source=:memory:")),
            m => m.UseInMemory().UseOutbox<TestDbContext>());
        using var scope = host.Services.CreateScope();

        var ex = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<IOutbox>().Begin(scope.ServiceProvider.GetRequiredService<UnmappedDbContext>()));
        Assert.Contains("UnmappedDbContext", ex.Message);
    }

    /// <summary>The claim's order is indexed, with AvailableAt included where the database can, so a claim reads only the batch it takes.</summary>
    [Fact]
    public void AddFoundatioOutbox_IndexesTheClaimOrder()
    {
        using var db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite("Data Source=:memory:").Options);

        var index = Assert.Single(db.Model.FindEntityType(typeof(OutboxMessage))!.GetIndexes());

        Assert.Equal([nameof(OutboxMessage.ParkedAt), nameof(OutboxMessage.CreatedAt)], index.Properties.Select(p => p.Name));
        Assert.Equal([nameof(OutboxMessage.AvailableAt)], (string[])index["SqlServer:Include"]!);
        Assert.Equal([nameof(OutboxMessage.AvailableAt)], (string[])index["Npgsql:IndexInclude"]!);
    }

    /// <summary>The outbox's interceptor comes after the app's own, and an app's check that its interceptor runs last can recognise and skip it.</summary>
    [Fact]
    public void UseOutbox_AddsARecognisableInterceptorAfterTheAppsOwn()
    {
        var guard = new LastSaveGuard();
        using var host = BuildHost(s => s.AddDbContext<TestDbContext>(o => o.UseSqlite("Data Source=:memory:").AddInterceptors(guard)), m => m.UseInMemory().UseOutbox<TestDbContext>());
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();

        var interceptors = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors!.ToList();

        Assert.IsType<OutboxInterceptor>(interceptors[^1]);
        Assert.Same(guard, interceptors.Where(i => i is not OutboxInterceptor).Last());
    }

    private sealed class LastSaveGuard : SaveChangesInterceptor;

    [Fact]
    public void UseOutbox_Twice_Throws()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddFoundatioMessaging(m => m.UseInMemory().UseOutbox<TestDbContext>().UseOutbox<TestDbContext>()));
    }

    /// <summary>
    /// The test harness waits for the outbox to send what was committed; the message then reaches its handler, the job
    /// runs, and the harness records both. A rolled-back transaction's message and job never happen. Mistakes such as
    /// Delay with DeliverAt throw when the message is staged.
    /// </summary>
    [Fact]
    public async Task TestHarness_WaitForIdle_WaitsForTheOutbox()
    {
        string path = Path.Combine(Path.GetTempPath(), $"outbox_harness_{Guid.NewGuid():N}.db");
        int handled = 0;
        using var host = BuildHost(s => s.AddDbContext<TestDbContext>(o => o.UseSqlite($"Data Source={path}"))
                .AddFoundatioJobs(j => j.AddJob<OutboxJobHandler>())
                .AddFoundatioTestHarness(),
            m => m.UseOutbox<TestDbContext>().AddConsumer<OutboxCommand>((_, _, _) =>
            {
                handled++;
                return Task.CompletedTask;
            }));
        try
        {
            await using (var scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync(TestCancellationToken);

            await host.StartAsync(TestCancellationToken);
            var harness = host.Services.GetRequiredService<FoundatioTestHarness>();
            var status = host.Services.GetRequiredService<MessagingStatus>();
            Assert.Contains(status.GetProcessors(), p => p.Name == "outbox");

            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                var messages = host.Services.GetRequiredService<IMessageClient>();
                var jobs = host.Services.GetRequiredService<IJobClient>();
                using (host.Services.GetRequiredService<IOutbox>().Begin(db))
                {
                    await Assert.ThrowsAsync<ArgumentException>(() => messages.SendAsync(new OutboxCommand(), new SendOptions { Delay = TimeSpan.FromSeconds(1), DeliverAt = DateTimeOffset.UtcNow }, TestCancellationToken));
                    await messages.SendAsync(new OutboxCommand { Value = 7 }, cancellationToken: TestCancellationToken);
                    await jobs.EnqueueAsync(new OutboxJob { Value = 8 }, cancellationToken: TestCancellationToken);
                    Assert.Empty(harness.Sent<OutboxCommand>());
                    await db.SaveChangesAsync(TestCancellationToken);
                }

                await using var transaction = await db.Database.BeginTransactionAsync(TestCancellationToken);
                using (host.Services.GetRequiredService<IOutbox>().Begin(db))
                {
                    await messages.SendAsync(new OutboxCommand { Value = 9 }, cancellationToken: TestCancellationToken);
                    await jobs.EnqueueAsync(new OutboxJob { Value = 10 }, cancellationToken: TestCancellationToken);
                    await db.SaveChangesAsync(TestCancellationToken);
                }

                await transaction.RollbackAsync(TestCancellationToken);
            }

            await harness.WaitForIdleAsync(cancellationToken: TestCancellationToken);

            Assert.Equal(7, Assert.Single(harness.Sent<OutboxCommand>()).Value);
            Assert.Equal(1, handled);
            Assert.Equal(new OutboxJob { Value = 8 }, Assert.Single(harness.JobRuns).Arguments);
            Assert.Equal(ProcessingState.Running, status.GetProcessors().Single(p => p.Name == "outbox").State);
            await host.StopAsync(TestCancellationToken);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    /// <summary>An outbox resolved in a request scope runs the app's outgoing middleware in that scope, so it stamps the request's tenant.</summary>
    [Fact]
    public async Task Begin_FromARequestScope_RunsTheOutgoingMiddlewareInThatScope()
    {
        string path = Path.Combine(Path.GetTempPath(), $"outbox_outgoing_{Guid.NewGuid():N}.db");
        string? received = null;
        using var host = BuildHost(s => s.AddDbContext<TestDbContext>(o => o.UseSqlite($"Data Source={path}")).AddScoped<RequestTenant>().AddFoundatioTestHarness(),
            m => m
                .UseOutgoingMiddleware((context, next, _) =>
                {
                    if (context.Services.GetRequiredService<RequestTenant>().Id is { } tenant)
                        context.Headers["tenant-id"] = tenant;

                    return next();
                })
                .UseOutbox<TestDbContext>()
                .AddConsumer<OutboxCommand>((_, context, _) =>
                {
                    received = context.Headers.GetValueOrDefault("tenant-id");
                    return Task.CompletedTask;
                }));
        try
        {
            await using (var scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync(TestCancellationToken);

            await host.StartAsync(TestCancellationToken);
            await using (var request = host.Services.CreateAsyncScope())
            {
                request.ServiceProvider.GetRequiredService<RequestTenant>().Id = "acme";
                var db = request.ServiceProvider.GetRequiredService<TestDbContext>();
                using (request.ServiceProvider.GetRequiredService<IOutbox>().Begin(db))
                {
                    await request.ServiceProvider.GetRequiredService<IMessageClient>().SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
                    await db.SaveChangesAsync(TestCancellationToken);
                }
            }

            await host.Services.GetRequiredService<FoundatioTestHarness>().WaitForIdleAsync(TimeSpan.FromSeconds(5), TestCancellationToken);
            Assert.Equal("acme", received);
            await host.StopAsync(TestCancellationToken);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private sealed class RequestTenant
    {
        public string? Id { get; set; }
    }

    /// <summary>Pooled contexts and context factories get the outbox's interceptor too, so a commit wakes the dispatcher at once.</summary>
    [Theory]
    [InlineData("pool")]
    [InlineData("factory")]
    public async Task UseOutbox_WithAPooledContextOrAFactory_SendsAtCommit(string registration)
    {
        string path = Path.Combine(Path.GetTempPath(), $"outbox_{registration}_{Guid.NewGuid():N}.db");
        using var host = BuildHost(s =>
        {
            if (registration == "pool")
                s.AddDbContextPool<TestDbContext>(o => o.UseSqlite($"Data Source={path}"));
            else
                s.AddDbContextFactory<TestDbContext>(o => o.UseSqlite($"Data Source={path}"));
            s.AddFoundatioTestHarness();
        }, m => m.UseOutbox<TestDbContext>(o => o.PollInterval = TimeSpan.FromMinutes(5)));
        try
        {
            await using (var scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync(TestCancellationToken);

            await host.StartAsync(TestCancellationToken);
            var harness = host.Services.GetRequiredService<FoundatioTestHarness>();
            await Task.Delay(300, TestCancellationToken);

            await using (var scope = host.Services.CreateAsyncScope())
            {
                await using var created = registration == "factory" ? await host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync(TestCancellationToken) : null;
                var db = created ?? scope.ServiceProvider.GetRequiredService<TestDbContext>();
                using (host.Services.GetRequiredService<IOutbox>().Begin(db))
                    await host.Services.GetRequiredService<IMessageClient>().SendAsync(new OutboxCommand { Value = 3 }, cancellationToken: TestCancellationToken);
                await db.SaveChangesAsync(TestCancellationToken);
            }

            await harness.WaitForIdleAsync(TimeSpan.FromSeconds(5), TestCancellationToken);
            Assert.Equal(3, Assert.Single(harness.Sent<OutboxCommand>()).Value);
            await host.StopAsync(TestCancellationToken);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private IHost BuildHost(Action<IServiceCollection> configureServices, Action<FoundatioMessagingBuilder> configure)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ILoggerFactory>(Log);
        configureServices(builder.Services);
        builder.Services.AddFoundatioMessaging(m => configure(m.UseServiceName("outbox-tests")));
        return builder.Build();
    }
}

public sealed class OutboxJobHandler : IJobHandler<OutboxJob>
{
    public Task HandleAsync(OutboxJob arguments, IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
