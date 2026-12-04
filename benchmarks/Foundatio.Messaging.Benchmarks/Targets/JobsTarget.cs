using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging.Benchmarks.Targets;

[Job(Name = "bench.job")]
public sealed record BenchJob(BenchMessage Message);

/// <summary>
/// Durable jobs on a job store (<c>--api jobs --transport inmemory|redis|sqlserver</c>): a send enqueues a job carrying
/// the message, and handling runs a job worker with the concurrency as its slots. Patterns, groups and delays don't apply.
/// </summary>
public sealed class JobsTarget(BenchOptions options, BrokerCalls calls) : BenchTargetBase(options)
{
    private static InMemoryJobStore? _inMemory;
    private IHost? _producer;
    private IHost? _worker;
    private IJobClient? _client;
    private static Func<BenchMessage, ValueTask>? _handler;

    private IJobClient Client
    {
        get
        {
            if (_client is not null)
                return _client;

            _producer = BuildHost(Options.Concurrency, work: false);
            _producer.StartAsync().GetAwaiter().GetResult();
            return _client = _producer.Services.GetRequiredService<IJobClient>();
        }
    }

    public override Task SendAsync(BenchMessage message, CancellationToken cancellationToken) => Client.EnqueueAsync(new BenchJob(message), cancellationToken: cancellationToken);

    public override async Task SendBatchAsync(IReadOnlyList<BenchMessage> messages, CancellationToken cancellationToken)
    {
        var enqueues = new Task[messages.Count];
        for (int i = 0; i < messages.Count; i++)
            enqueues[i] = Client.EnqueueAsync(new BenchJob(messages[i]), cancellationToken: cancellationToken);

        await Task.WhenAll(enqueues);
    }

    public override async Task StartAsync(int concurrency, Func<BenchMessage, ValueTask> handler, CancellationToken cancellationToken)
    {
        _handler = handler;
        _worker = BuildHost(concurrency, work: true);
        await _worker.StartAsync(cancellationToken);
    }

    public override async Task StopAsync()
    {
        foreach (var host in new[] { _worker, _producer })
        {
            if (host is null)
                continue;

            await host.StopAsync();
            host.Dispose();
        }

        _worker = _producer = null;
        _client = null;
    }

    private IHost BuildHost(int concurrency, bool work)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddFoundatioJobs(j =>
        {
            switch (Options.Transport)
            {
                case "inmemory":
                    j.UseStore(_inMemory ??= new InMemoryJobStore());
                    break;
                case "redis":
                    j.UseRedis(((RedisCalls)calls).Connection, new RedisJobStoreOptions { Prefix = "bench:jobs:" + Options.Name });
                    break;
                case "sqlserver":
                    j.UseSqlServer(Options.SqlServer, new SqlServerJobStoreOptions { Schema = SqlServerSchema });
                    break;
                default:
                    throw new ArgumentException($"No job store for {Options.Transport}");
            }

            j.Configure(o =>
            {
                o.MaxConcurrency = concurrency;
                o.RetainSucceededFor = TimeSpan.Zero;
            });
            if (work)
                j.AddJob<BenchJobHandler>();
        });

        return builder.Build();
    }

    /// <summary>A schema of the run's own, so jobs a run leaves behind never reach the next one.</summary>
    private string SqlServerSchema => "bench_" + Options.Name;

    public override async Task CleanupAsync()
    {
        if (Options.Transport != "sqlserver")
            return;

        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(Options.SqlServer);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE IF EXISTS [{SqlServerSchema}].[jobs]; DROP TABLE IF EXISTS [{SqlServerSchema}].[job_keys]; IF SCHEMA_ID(N'{SqlServerSchema}') IS NOT NULL EXEC(N'DROP SCHEMA [{SqlServerSchema}]');";
        await command.ExecuteNonQueryAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await StopAsync();
        await base.DisposeAsync();
    }

    public sealed class BenchJobHandler : IJobHandler<BenchJob>
    {
        public async Task HandleAsync(BenchJob arguments, IJobContext context, CancellationToken cancellationToken) => await _handler!(arguments.Message);
    }
}
