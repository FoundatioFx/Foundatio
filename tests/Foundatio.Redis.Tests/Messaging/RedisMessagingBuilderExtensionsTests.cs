using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs.Store;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Tests.Utility;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;
using Xunit;

namespace Foundatio.Redis.Tests.Messaging;

public class RedisMessagingBuilderExtensionsTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    [Fact]
    public async Task UseRedis_WithARegisteredConnection_DeliversToAConsumerAndDisposesTheTransport()
    {
        // Arrange
        var muxer = SharedConnection.GetMuxer(Log);
        Assert.SkipWhen(muxer is null, "RedisConnectionString is not configured.");
        var received = new TaskCompletionSource<Ping>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddFoundatioMessaging(m => m
            .UseRedis(new RedisMessageTransportOptions { Prefix = $"foundatio-tests:helpers-{Guid.NewGuid():N}" })
            .UseServiceName("helpers")
            .AddConsumer<Ping>((ping, _, _) =>
            {
                received.TrySetResult(ping);
                return Task.CompletedTask;
            }));
        services.AddSingleton<IConnectionMultiplexer>(muxer);
        var provider = services.BuildServiceProvider();
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        foreach (var hostedService in hostedServices)
            await hostedService.StartAsync(TestCancellationToken);

        // Act
        await provider.GetRequiredService<IMessageClient>().SendAsync(new Ping("hello"), cancellationToken: TestCancellationToken);
        var ping = await received.Task.WaitAsync(TimeSpan.FromSeconds(30), TestCancellationToken);
        var transport = Assert.IsType<RedisMessageTransport>(provider.GetRequiredService<IMessageTransport>());
        foreach (var hostedService in Enumerable.Reverse(hostedServices))
            await hostedService.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();

        // Assert
        Assert.Equal("hello", ping.Text);
        Assert.Same(Log, transport.Options.LoggerFactory);
        Assert.True(transport.IsDisposed);
    }

    [Fact]
    public async Task AddLegacyMessageBus_WhenTheHostStops_DeletesItsInstanceSubscription()
    {
        // Arrange
        var muxer = SharedConnection.GetMuxer(Log);
        Assert.SkipWhen(muxer is null, "RedisConnectionString is not configured.");
        string prefix = $"foundatio-tests:legacy-stop-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton<IConnectionMultiplexer>(muxer);
        services.AddFoundatioMessaging(m => m.UseRedis(new RedisMessageTransportOptions { Prefix = prefix }).AddLegacyMessageBus());
        await using var provider = services.BuildServiceProvider();
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        foreach (var hostedService in hostedServices)
            await hostedService.StartAsync(TestCancellationToken);
        await provider.GetRequiredService<IMessageBus>().SubscribeAsync<Ping>(_ => { }, TestCancellationToken);
        string instances = $"{prefix}:{{t:messages}}:instances";
        Assert.Equal(1, await muxer.GetDatabase().SortedSetLengthAsync(instances));

        // Act
        foreach (var hostedService in Enumerable.Reverse(hostedServices))
            await hostedService.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, await muxer.GetDatabase().SortedSetLengthAsync(instances));
    }

    [Fact]
    public async Task UseRedis_WithAConnectionAndOptions_KeepsWhatTheOptionsSetAndFillsTheRestFromServices()
    {
        // Arrange
        var muxer = SharedConnection.GetMuxer(Log);
        Assert.SkipWhen(muxer is null, "RedisConnectionString is not configured.");
        var timeProvider = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddFoundatioMessaging(m => m.UseRedis(muxer, new RedisMessageTransportOptions { Prefix = "foundatio-tests:helpers", LoggerFactory = NullLoggerFactory.Instance }));
        await using var provider = services.BuildServiceProvider();

        // Act
        var transport = Assert.IsType<RedisMessageTransport>(provider.GetRequiredService<IMessageTransport>());

        // Assert
        Assert.Equal("foundatio-tests:helpers", transport.Options.Prefix);
        Assert.Same(NullLoggerFactory.Instance, transport.Options.LoggerFactory);
        Assert.Same(timeProvider, transport.TimeProvider);
    }

    [Fact]
    public async Task UseRedis_WithAConnectionString_RegistersOneConnectionForMessagingAndJobsAndDisposesIt()
    {
        // Arrange
        string? connectionString = Configuration.GetConnectionString("RedisConnectionString");
        Assert.SkipWhen(String.IsNullOrEmpty(connectionString), "RedisConnectionString is not configured.");
        var services = new ServiceCollection();
        services.AddFoundatioMessaging(m => m.UseRedis(connectionString, new RedisMessageTransportOptions { Prefix = "foundatio-tests:helpers" }));
        services.AddFoundatioJobs(j => j.UseRedis(connectionString));
        var provider = services.BuildServiceProvider();

        // Act
        var transport = Assert.IsType<RedisMessageTransport>(provider.GetRequiredService<IMessageTransport>());
        Assert.IsType<RedisJobStore>(provider.GetRequiredService<IJobStore>());
        var connection = Assert.Single(provider.GetServices<IConnectionMultiplexer>());
        bool connected = connection.IsConnected;
        await provider.DisposeAsync();

        // Assert
        Assert.Equal("foundatio-tests:helpers", transport.Options.Prefix);
        Assert.True(connected);
        Assert.False(connection.IsConnected);
    }

    [Fact]
    public async Task UseRedis_WithAConnectionStringInOptionsFromServices_ConnectsAndDeliversWithoutARegisteredConnection()
    {
        // Arrange
        string? connectionString = Configuration.GetConnectionString("RedisConnectionString");
        Assert.SkipWhen(String.IsNullOrEmpty(connectionString), "RedisConnectionString is not configured.");
        string prefix = $"foundatio-tests:helpers-{Guid.NewGuid():N}";
        var received = new TaskCompletionSource<Ping>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(new RedisSettings(connectionString));
        services.AddFoundatioMessaging(m => m
            .UseRedis(sp => new RedisMessageTransportOptions { ConnectionString = sp.GetRequiredService<RedisSettings>().ConnectionString, Prefix = prefix })
            .UseServiceName("helpers")
            .AddConsumer<Ping>((ping, _, _) =>
            {
                received.TrySetResult(ping);
                return Task.CompletedTask;
            }));
        services.AddFoundatioJobs(j => j.UseRedis(new RedisJobStoreOptions { ConnectionString = connectionString, Prefix = prefix }));
        var provider = services.BuildServiceProvider();
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        foreach (var hostedService in hostedServices)
            await hostedService.StartAsync(TestCancellationToken);

        // Act
        await provider.GetRequiredService<IMessageClient>().SendAsync(new Ping("configured"), cancellationToken: TestCancellationToken);
        var ping = await received.Task.WaitAsync(TimeSpan.FromSeconds(30), TestCancellationToken);
        Assert.IsType<RedisJobStore>(provider.GetRequiredService<IJobStore>());
        foreach (var hostedService in Enumerable.Reverse(hostedServices))
            await hostedService.StopAsync(CancellationToken.None);
        bool registered = provider.GetService<IConnectionMultiplexer>() is not null;
        await provider.DisposeAsync();

        // Assert
        Assert.Equal("configured", ping.Text);
        Assert.False(registered);
    }

    [Fact]
    public async Task UseRedis_WithAConnectionString_LogsOnlyTheConnectionsWarningsAndErrors()
    {
        // Arrange
        string? connectionString = Configuration.GetConnectionString("RedisConnectionString");
        Assert.SkipWhen(String.IsNullOrEmpty(connectionString), "RedisConnectionString is not configured.");
        var log = new TestLogger(o => o.DefaultLogLevel = LogLevel.Trace);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(log);
        services.AddFoundatioJobs(j => j.UseRedis(connectionString));
        var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<IConnectionMultiplexer>();
        bool connected = connection.IsConnected;
        await provider.DisposeAsync();

        // Assert
        Assert.True(connected);
        Assert.DoesNotContain(log.LogEntries, e => e.CategoryName.StartsWith("StackExchange.Redis", StringComparison.Ordinal) && e.LogLevel < LogLevel.Warning);
    }

    [Fact]
    public async Task UseRedis_WithAConnectionStringToADownServer_LogsTheConnectionErrors()
    {
        // Arrange
        var log = new TestLogger(o => o.DefaultLogLevel = LogLevel.Trace);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(log);
        services.AddFoundatioJobs(j => j.UseRedis("127.0.0.1:1,connectTimeout=200,connectRetry=0"));
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<IConnectionMultiplexer>();

        // Assert
        Assert.False(connection.IsConnected);
        Assert.Contains(log.LogEntries, e => e.CategoryName.StartsWith("StackExchange.Redis", StringComparison.Ordinal) && e.LogLevel >= LogLevel.Warning);
        Assert.DoesNotContain(log.LogEntries, e => e.CategoryName.StartsWith("StackExchange.Redis", StringComparison.Ordinal) && e.LogLevel < LogLevel.Warning);
    }

    [Fact]
    public void UseRedis_WithAConnectionStringAndAnotherConnection_Throws()
    {
        var registered = new ServiceCollection();
        registered.AddSingleton<IConnectionMultiplexer>(_ => throw new InvalidOperationException("not created"));
        var exception = Assert.Throws<InvalidOperationException>(() => registered.AddFoundatioMessaging(m => m.UseRedis("localhost:6379")));
        Assert.Contains("UseRedis()", exception.Message);

        var other = new ServiceCollection();
        other.AddFoundatioMessaging(m => m.UseRedis("localhost:6379"));
        exception = Assert.Throws<InvalidOperationException>(() => other.AddFoundatioJobs(j => j.UseRedis("localhost:6380")));
        Assert.Contains("connection string", exception.Message);
    }

    [Fact]
    public async Task UseRedis_WithoutARegisteredConnection_ThrowsWhenTheTransportIsCreated()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddFoundatioMessaging(m => m.UseRedis(_ => new RedisMessageTransportOptions()));
        await using var provider = services.BuildServiceProvider();

        // Act
        var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IMessageTransport>());

        // Assert
        Assert.Contains(nameof(IConnectionMultiplexer), exception.Message);
    }

    [Fact]
    public async Task UseRedis_WithAMessagingClock_UsesItOverTheRegisteredOne()
    {
        // Arrange
        var muxer = SharedConnection.GetMuxer(Log);
        Assert.SkipWhen(muxer is null, "RedisConnectionString is not configured.");
        var messagingClock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddFoundatioMessaging(m => m.UseRedis(muxer).Configure(o => o.TimeProvider = messagingClock));
        await using var provider = services.BuildServiceProvider();

        // Act
        var transport = Assert.IsType<RedisMessageTransport>(provider.GetRequiredService<IMessageTransport>());

        // Assert
        Assert.Same(messagingClock, transport.Options.TimeProvider);
    }

    public record Ping(string Text);

    private sealed record RedisSettings(string ConnectionString);
}
