using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging.Benchmarks.Targets;

/// <summary>
/// The Entity Framework Core outbox on SQL Server (<c>--api outbox --transport inmemory|sqlserver</c>): a send stores the
/// message in the outbox table in its own transaction (a batch in one), and the producer host's dispatcher sends it on
/// to the transport, where a consumer host handles it. The producer host starts with the consumer, so a consume run
/// stages its backlog before any dispatcher runs and measures how fast the dispatcher drains it.
/// </summary>
public sealed class OutboxTarget(BenchOptions options) : BenchTargetBase(options)
{
    private IHost? _producer;
    private IHost? _consumer;
    private bool _producerStarted;
    private Func<BenchMessage, ValueTask>? _handler;
    private InMemoryMessageTransport? _inMemory;

    private string Schema => "bench_outbox_" + Options.Name;

    public override async Task InitAsync(CancellationToken cancellationToken)
    {
        var producer = Producer;
        await using var scope = producer.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BenchDbContext>();
        await DropAsync(db);
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(cancellationToken);
        if (Options.Transport == "sqlserver")
        {
            var transport = producer.Services.GetRequiredService<IMessageTransport>();
            await (await transport.CreateReceiverAsync(MessageSource.Queue(Options.Name), new ReceiverOptions(), cancellationToken)).DisposeAsync();
        }
    }

    private IHost Producer => _producer ??= BuildHost(Options.Concurrency, producer: true);

    public override async Task SendAsync(BenchMessage message, CancellationToken cancellationToken) => await SendBatchAsync([message], cancellationToken);

    public override async Task SendBatchAsync(IReadOnlyList<BenchMessage> messages, CancellationToken cancellationToken)
    {
        var services = Producer.Services;
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BenchDbContext>();
        var client = scope.ServiceProvider.GetRequiredService<IMessageClient>();
        using (services.GetRequiredService<IOutbox>().Begin(db))
        {
            foreach (var message in messages)
                await client.SendAsync(message, cancellationToken: cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public override async Task StartAsync(int concurrency, Func<BenchMessage, ValueTask> handler, CancellationToken cancellationToken)
    {
        _handler = handler;
        _consumer = BuildHost(concurrency, producer: false);
        await _consumer.StartAsync(cancellationToken);
        await Producer.StartAsync(cancellationToken);
        _producerStarted = true;
    }

    public override async Task StopAsync()
    {
        foreach (var host in new[] { _producer, _consumer })
        {
            if (host is null)
                continue;

            if (host != _producer || _producerStarted)
                await host.StopAsync();
        }

        _consumer?.Dispose();
        _consumer = null;
        _producerStarted = false;
    }

    public override async Task CleanupAsync()
    {
        await using var scope = Producer.Services.CreateAsyncScope();
        await DropAsync(scope.ServiceProvider.GetRequiredService<BenchDbContext>());
        if (Options.Transport == "sqlserver")
            await Producer.Services.GetRequiredService<IMessageTransport>().DeleteAsync(MessageSource.Queue(Options.Name));
        _producer?.Dispose();
        _producer = null;
    }

    private async Task DropAsync(BenchDbContext db)
    {
        // The schema is the run's name, letters and digits only.
        string sql = $"DROP TABLE IF EXISTS [{Schema}].[{OutboxModelBuilderExtensions.DefaultTableName}]; IF SCHEMA_ID(N'{Schema}') IS NOT NULL EXEC(N'DROP SCHEMA [{Schema}]');";
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private IHost BuildHost(int concurrency, bool producer)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        string schema = Schema;
        if (producer)
            builder.Services.AddDbContext<BenchDbContext>(o => o.UseSqlServer(Options.SqlServer).ReplaceService<IModelCacheKeyFactory, BenchModelCacheKeyFactory>(), optionsLifetime: ServiceLifetime.Singleton);
        builder.Services.AddSingleton(new BenchSchema(schema));
        builder.Services.AddFoundatioMessaging(m =>
        {
            if (Options.Transport == "sqlserver")
                m.UseSqlServer(Options.SqlServer, new SqlServerMessageTransportOptions { Schema = "bench" });
            else
                m.UseTransport(_inMemory ??= new InMemoryMessageTransport());
            m.UseServiceName("bench");
            m.MapMessage<BenchMessage>("bench.message", queue: Options.Name);
            if (producer)
                m.UseOutbox<BenchDbContext>(o => o.BatchSize = Options.BatchSize);
            else
                m.AddConsumer<BenchMessage>((message, _, _) => _handler!(message).AsTask(), new HandlerOptions { MaxConcurrency = concurrency });
        });

        return builder.Build();
    }

    public override async ValueTask DisposeAsync()
    {
        await StopAsync();
        _producer?.Dispose();
        await base.DisposeAsync();
    }

    public sealed record BenchSchema(string Name);

    public sealed class BenchDbContext(DbContextOptions<BenchDbContext> options, BenchSchema schema) : DbContext(options)
    {
        public string Schema { get; } = schema.Name;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema(Schema);
            modelBuilder.AddFoundatioOutbox();
        }
    }

    private sealed class BenchModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), ((BenchDbContext)context).Schema, designTime);
    }
}
