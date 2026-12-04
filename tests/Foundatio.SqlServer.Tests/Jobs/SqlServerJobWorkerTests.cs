using System;
using System.Threading.Tasks;
using Foundatio.Jobs.Store;
using Foundatio.Tests.Jobs;
using Microsoft.Data.SqlClient;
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
