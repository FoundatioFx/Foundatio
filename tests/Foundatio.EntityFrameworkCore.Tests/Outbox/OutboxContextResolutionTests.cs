using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Tests.Messaging;
using Foundatio.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Foundatio.EntityFrameworkCore.Tests.Outbox;

/// <summary>
/// Building a context's options doesn't resolve messaging, so an app whose logger provider writes through the outbox's
/// own context (an audit or log table) can create the context at design time and run.
/// </summary>
public class OutboxContextResolutionTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    /// <summary>What <c>dotnet ef</c> does without a design-time factory: builds the app's host, doesn't start it, and resolves the context.</summary>
    [Fact]
    public void ResolveContext_FromTheAppsHostWithALoggerThatWritesThroughIt_DoesNotResolveMessaging()
    {
        string path = NewDatabasePath();
        try
        {
            using var host = AuditedApp.CreateHost(path);
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

            Assert.Contains("FoundatioOutbox", db.Database.GenerateCreateScript());
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    /// <summary>What <c>dotnet ef</c> does with an <see cref="IDesignTimeDbContextFactory{TContext}"/> that builds the app's services.</summary>
    [Fact]
    public void CreateDbContext_FromADesignTimeFactoryThatBuildsTheAppsServices_DoesNotResolveMessaging()
    {
        string path = NewDatabasePath();
        var factory = new AuditDbContextDesignTimeFactory();
        try
        {
            using var db = factory.CreateDbContext([path]);

            Assert.Contains("FoundatioOutbox", db.Database.GenerateCreateScript());
        }
        finally
        {
            factory.Dispose();
            DeleteDatabase(path);
        }
    }

    /// <summary>The running app logs through the context, and the outbox still sends what a save commits.</summary>
    [Fact]
    public async Task StartAsync_WithALoggerThatWritesThroughTheContext_LogsAndSendsThroughTheOutbox()
    {
        string path = NewDatabasePath();
        var handled = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var host = AuditedApp.CreateHost(path, m => m.AddConsumer<OutboxCommand>((command, context, _) =>
            {
                context.Services.GetRequiredService<ILoggerFactory>().CreateLogger(AuditedApp.AuditCategory).LogInformation("Handled order {OrderId}", command.Value);
                handled.TrySetResult(command.Value);
                return Task.CompletedTask;
            }));
            await using (var scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.EnsureCreatedAsync(TestCancellationToken);

            await host.StartAsync(TestCancellationToken);
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
                host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(AuditedApp.AuditCategory).LogInformation("Submitting order {OrderId}", 42);
                using (scope.ServiceProvider.GetRequiredService<IOutbox>().Begin(db))
                {
                    db.Orders.Add(new Order { Status = "Submitted" });
                    await scope.ServiceProvider.GetRequiredService<IMessageClient>().SendAsync(new OutboxCommand { Value = 42 }, cancellationToken: TestCancellationToken);
                    await db.SaveChangesAsync(TestCancellationToken);
                }
            }

            Assert.Equal(42, await handled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken));
            await host.StopAsync(TestCancellationToken);

            await using (var scope = host.Services.CreateAsyncScope())
            {
                var entries = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().AuditEntries.Select(e => e.Message).ToListAsync(TestCancellationToken);
                Assert.Equal(["Submitting order 42", "Handled order 42"], entries);
            }
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    private static string NewDatabasePath() => Path.Combine(Path.GetTempPath(), $"outbox_audit_{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}

/// <summary>An app whose logger provider writes the <see cref="AuditCategory"/> logs to a table of the outbox's context.</summary>
internal static class AuditedApp
{
    public const string AuditCategory = "Audit";

    public static IHost CreateHost(string path, Action<FoundatioMessagingBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Logging.ClearProviders();
        ConfigureServices(builder.Services, path, configure);
        return builder.Build();
    }

    public static void ConfigureServices(IServiceCollection services, string path, Action<FoundatioMessagingBuilder>? configure = null)
    {
        services.AddDbContextFactory<AuditDbContext>(o => o.UseSqlite($"Data Source={path}"));
        services.AddSingleton<ILoggerProvider, AuditLoggerProvider>();
        services.AddFoundatioMessaging(m =>
        {
            m.UseServiceName("outbox-audit-tests").UseInMemory().UseOutbox<AuditDbContext>();
            configure?.Invoke(m);
        });
    }

    private sealed class AuditLoggerProvider(IDbContextFactory<AuditDbContext> contexts) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => categoryName == AuditCategory ? new AuditLogger(contexts) : NullLogger.Instance;

        public void Dispose()
        {
        }
    }

    private sealed class AuditLogger(IDbContextFactory<AuditDbContext> contexts) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            using var db = contexts.CreateDbContext();
            db.AuditEntries.Add(new AuditEntry { Message = formatter(state, exception) });
            db.SaveChanges();
        }
    }
}

/// <summary>A design-time factory that builds the app's services, as one does to share the app's configuration with <c>dotnet ef</c>.</summary>
public sealed class AuditDbContextDesignTimeFactory : IDesignTimeDbContextFactory<AuditDbContext>, IDisposable
{
    private readonly List<ServiceProvider> _providers = [];

    public AuditDbContext CreateDbContext(string[] args)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        AuditedApp.ConfigureServices(services, args[0]);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        _providers.Add(provider);
        return provider.GetRequiredService<IDbContextFactory<AuditDbContext>>().CreateDbContext();
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
    }
}

public sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>().Property(o => o.Status).HasMaxLength(50);
        modelBuilder.AddFoundatioOutbox();
    }
}

public sealed class AuditEntry
{
    public int Id { get; set; }
    public string Message { get; set; } = "";
}
