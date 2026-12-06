using System;
using System.Collections.Generic;
using System.Linq;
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
/// the message, and handling runs <c>--workers</c> job workers (default 1) with the concurrency as each one's slots, keeping
/// succeeded jobs for <c>--retain-ms</c> (default 0). Patterns, groups and delays don't apply.
/// </summary>
public sealed class JobsTarget(BenchOptions options, BrokerCalls calls) : BenchTargetBase(options)
{
    private static InMemoryJobStore? _inMemory;
    private IHost? _producer;
    private readonly List<IHost> _workers = [];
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
        // Each worker is a host of its own, with its own runtime and store, so they share only the database, as
        // worker processes do; a job enqueued by the producer host wakes none of them in-process.
        for (int i = 0; i < Options.Workers; i++)
        {
            var worker = BuildHost(concurrency, work: true);
            _workers.Add(worker);
            await worker.StartAsync(cancellationToken);
        }
    }

    public override async Task StopAsync()
    {
        foreach (var host in _workers.Append(_producer))
        {
            if (host is null)
                continue;

            await host.StopAsync();
            host.Dispose();
        }

        _workers.Clear();
        _producer = null;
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
                o.RetainSucceededFor = Options.Retain ?? TimeSpan.Zero;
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
