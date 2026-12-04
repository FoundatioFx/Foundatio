using System;
using System.IO;
using System.Threading.Tasks;
using Foundatio.Tests.Utility;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Foundatio.EntityFrameworkCore.Tests.Outbox;

public class SqlServerOutboxTests(ITestOutputHelper output) : EntityFrameworkOutboxTestsBase(output)
{
    protected virtual string DatabaseName => "outbox_sqlserver";

    protected override void ConfigureDbContext(DbContextOptionsBuilder options)
        => options.UseSqlServer(TestDatabases.SqlServer(DatabaseName));
}

/// <summary>
/// The suite on a database with READ_COMMITTED_SNAPSHOT on, as Azure SQL has by default: the claim's UPDLOCK, READPAST
/// must still take locks and skip claimed rows.
/// </summary>
public class SqlServerSnapshotOutboxTests(ITestOutputHelper output) : SqlServerOutboxTests(output)
{
    protected override string DatabaseName => "outbox_sqlserver_rcsi";

    protected override async Task OnCreatedAsync(TestDbContext db)
    {
        string enable = "ALTER DATABASE [" + DatabaseName + "] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE";
        await db.Database.ExecuteSqlRawAsync(enable, TestCancellationToken);
        bool enabled = await db.Database.SqlQuery<bool>($"SELECT is_read_committed_snapshot_on AS [Value] FROM sys.databases WHERE name = {DatabaseName}").SingleAsync(TestCancellationToken);
        Assert.True(enabled);
    }
}

public class PostgreSqlOutboxTests(ITestOutputHelper output) : EntityFrameworkOutboxTestsBase(output)
{
    protected override void ConfigureDbContext(DbContextOptionsBuilder options)
        => options.UseNpgsql(TestDatabases.PostgreSql("outbox_postgres"));
}

public class SqliteOutboxTests(ITestOutputHelper output) : EntityFrameworkOutboxTestsBase(output)
{
    private static readonly string DatabasePath = Path.Combine(Path.GetTempPath(), $"outbox_sqlite_{Environment.ProcessId}.db");

    protected override void ConfigureDbContext(DbContextOptionsBuilder options)
        => options.UseSqlite($"Data Source={DatabasePath};Default Timeout=30");

    [Fact(Skip = "SQLite doesn't take part in ambient transactions")]
    public override Task SaveInTransactionScope_SendsOnlyWhenItCompletes() => Task.CompletedTask;
}

internal static class TestDatabases
{
    public static string SqlServer(string database) => new SqlConnectionStringBuilder(Configuration.GetConnectionString("SqlServerConnectionString")) { InitialCatalog = database }.ConnectionString;

    public static string PostgreSql(string database) => new NpgsqlConnectionStringBuilder(Configuration.GetConnectionString("PostgreSqlConnectionString")) { Database = database }.ConnectionString;
}
