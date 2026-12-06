using System;
using System.IO;
using System.Threading.Tasks;
using Foundatio.Tests.Messaging;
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

    /// <summary>An idle dispatcher's polls are recognisable, so a tracing filter can drop the span each would otherwise produce.</summary>
    [Fact]
    public async Task IdleDispatcher_TagsEveryPoll()
    {
        string database = new SqlConnectionStringBuilder(TestDatabases.SqlServer(DatabaseName)).InitialCatalog;
        using var recorder = new SqlClientCommandRecorder(command => command.Connection?.Database == database && command.CommandText.Contains("FoundatioOutbox", StringComparison.Ordinal));
        await using var host = await StartHostAsync();
        recorder.Start();

        await Task.Delay(PollInterval * 5, TestCancellationToken);

        var commands = recorder.Commands;
        Assert.True(commands.Count >= 3, recorder.ToString());
        Assert.All(commands, c => Assert.True(c.IsBackground, c.Text));
    }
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
        string database = db.Database.GetDbConnection().Database;
        string enable = "ALTER DATABASE [" + database + "] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE";
        await db.Database.ExecuteSqlRawAsync(enable, TestCancellationToken);
        bool enabled = await db.Database.SqlQuery<bool>($"SELECT is_read_committed_snapshot_on AS [Value] FROM sys.databases WHERE name = {database}").SingleAsync(TestCancellationToken);
        Assert.True(enabled);
    }
}

/// <summary>
/// The suite on a database with READ_COMMITTED_SNAPSHOT off, the SQL Server default outside Azure SQL, which
/// <c>EnsureCreated</c> would otherwise turn on: reads must not wait on rows an app's open transaction holds.
/// </summary>
public class SqlServerLockingOutboxTests(ITestOutputHelper output) : SqlServerOutboxTests(output)
{
    protected override string DatabaseName => "outbox_sqlserver_locking";

    protected override Task OnCreatedAsync(TestDbContext db)
    {
        string disable = "ALTER DATABASE [" + db.Database.GetDbConnection().Database + "] SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE";
        return db.Database.ExecuteSqlRawAsync(disable, TestCancellationToken);
    }

    [Fact]
    public async Task GetStats_WhileAnAppTransactionHoldsAStagedMessage_DoesNotWaitForIt()
    {
        await using var host = await StartHostAsync();
        await using var work = await BeginAsync(host.Services, transaction: true);
        await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
        await work.SaveAsync();

        var stats = host.Store.GetStatsAsync(TestCancellationToken);
        Assert.Same(stats, await Task.WhenAny(stats, Task.Delay(TimeSpan.FromSeconds(5), TestCancellationToken)));
        Assert.Equal(0, (await stats).Pending);

        await work.CommitAsync();
        Assert.Equal(1, (await host.Store.GetStatsAsync(TestCancellationToken)).Pending);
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

/// <summary>The suites' databases; a database in the configured connection string prefixes their names, so runs on one server can be kept apart.</summary>
internal static class TestDatabases
{
    /// <summary>The connection string of <paramref name="database"/>, prefixed with the configured database's name, if any, so separate runs can share a server.</summary>
    public static string SqlServer(string database)
    {
        var builder = new SqlConnectionStringBuilder(Configuration.GetConnectionString("SqlServerConnectionString"));
        builder.InitialCatalog = Name(builder.InitialCatalog, database);
        return builder.ConnectionString;
    }

    /// <summary>The connection string of <paramref name="database"/>, prefixed with the configured database's name, if any.</summary>
    public static string PostgreSql(string database)
    {
        var builder = new NpgsqlConnectionStringBuilder(Configuration.GetConnectionString("PostgreSqlConnectionString"));
        builder.Database = Name(builder.Database, database);
        return builder.ConnectionString;
    }

    private static string Name(string? prefix, string database) => String.IsNullOrEmpty(prefix) ? database : prefix + "_" + database;
}
