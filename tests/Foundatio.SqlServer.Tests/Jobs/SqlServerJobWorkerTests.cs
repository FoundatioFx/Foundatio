using System;
using System.Linq;
using System.Threading.Tasks;
using Foundatio.Jobs.Store;
using Foundatio.Tests.Jobs;
using Foundatio.Tests.Utility;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.SqlServer.Tests.Jobs;

/// <summary>Runs job workers and the CRON scheduler on the SQL Server store, each test in a schema of its own.</summary>
public class SqlServerJobWorkerTests(ITestOutputHelper output) : JobWorkerTestsBase(output)
{
    private readonly string _schema = "workers_" + Guid.NewGuid().ToString("N")[..8];
    private string? _connectionString;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Assert.SkipWhen(SqlServerTestDatabase.ConfiguredConnectionString is null, "SqlServerConnectionString is not configured.");
        _connectionString = await SqlServerTestDatabase.GetAsync();
    }

    protected override IJobStore CreateStore() => new SqlServerJobStore(_connectionString!, new SqlServerJobStoreOptions { Schema = _schema });

    /// <summary>
    /// An idle worker claims, and sweeps finished jobs, on a timer; every statement it runs is recognisable, so a tracing
    /// filter can drop the spans they would otherwise produce every poll.
    /// </summary>
    [Fact]
    public async Task IdleWorker_TagsEveryStatementItRunsOnATimer()
    {
        // Arrange: the tables exist before recording starts.
        await Store.GetAsync("warm-up", TestCancellationToken);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddFoundatioJobs(j => j.UseStore(Store).Configure(o => o.PollInterval = TimeSpan.FromMilliseconds(100)).AddJob<ReportJob>());
        await using var provider = services.BuildServiceProvider();
        using var recorder = new SqlClientCommandRecorder(command => command.CommandText.Contains($"[{_schema}]", StringComparison.Ordinal));
        recorder.Start();

        // Act
        var hosted = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hosted)
            await service.StartAsync(TestCancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(1200), TestCancellationToken);
        foreach (var service in Enumerable.Reverse(hosted))
            await service.StopAsync(TestCancellationToken);

        // Assert
        var commands = recorder.Commands;
        Assert.True(commands.Count >= 3, recorder.ToString());
        Assert.All(commands, c => Assert.True(c.IsBackground, c.Text));
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_connectionString is null)
            return;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE IF EXISTS [{_schema}].[jobs]; DROP TABLE IF EXISTS [{_schema}].[job_keys]; IF SCHEMA_ID(N'{_schema}') IS NOT NULL EXEC(N'DROP SCHEMA [{_schema}]');";
        await command.ExecuteNonQueryAsync();
    }
}
