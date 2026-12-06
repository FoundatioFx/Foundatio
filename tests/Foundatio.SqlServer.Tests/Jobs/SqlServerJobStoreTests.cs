using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Tests.Jobs;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Foundatio.SqlServer.Tests.Jobs;

/// <summary>Runs the job store conformance suite against SQL Server, plus what only the SQL Server store does.</summary>
public class SqlServerJobStoreTests(ITestOutputHelper output) : JobStoreTestsBase(output)
{
    private string? _connectionString;

    /// <summary>The database under test; a subclass runs the suite on another one.</summary>
    protected virtual Task<string> GetDatabaseAsync() => SqlServerTestDatabase.GetAsync();

    protected string ConnectionString => _connectionString ?? throw new InvalidOperationException("The database is not ready.");

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Assert.SkipWhen(SqlServerTestDatabase.ConfiguredConnectionString is null, "SqlServerConnectionString is not configured.");
        _connectionString = await GetDatabaseAsync();
    }

    protected override IJobStore CreateStore() => new SqlServerJobStore(ConnectionString);

    [Fact]
    public async Task Operations_WhenTheServerIsUnreachable_ThrowJobStoreException()
    {
        IJobStore store = new SqlServerJobStore("Server=127.0.0.1,1;Database=none;User Id=sa;Password=x;Connect Timeout=1;TrustServerCertificate=true", new SqlServerJobStoreOptions { LoggerFactory = Log });
        var job = new JobInfo { Id = "unreachable-1", Name = "reports", CreatedAt = DateTimeOffset.UtcNow, AvailableAt = DateTimeOffset.UtcNow };
        var claim = new JobClaimRequest { Names = ["reports"], WorkerId = "w", LeaseDuration = TimeSpan.FromSeconds(30) };

        var create = await Assert.ThrowsAsync<JobStoreException>(() => store.CreateAsync(job, TestCancellationToken));
        Assert.IsType<SqlException>(create.InnerException);
        Assert.Contains("unreachable-1", create.Message);
        await Assert.ThrowsAsync<JobStoreException>(() => store.GetAsync("unreachable-1", TestCancellationToken));
        await Assert.ThrowsAsync<JobStoreException>(() => store.QueryAsync(new JobQuery(), TestCancellationToken));
        await Assert.ThrowsAsync<JobStoreException>(() => store.CountAsync(null, null, TestCancellationToken));
        await Assert.ThrowsAsync<JobStoreException>(() => store.ClaimAsync(claim, 10, TestCancellationToken));
        await Assert.ThrowsAsync<JobStoreException>(() => store.RenewAsync("unreachable-1", "token", TimeSpan.FromSeconds(30), TestCancellationToken));
        await Assert.ThrowsAsync<JobStoreException>(() => store.CompleteAsync("unreachable-1", "token", JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), TestCancellationToken));
        await Assert.ThrowsAsync<JobStoreException>(() => store.RequestCancellationAsync("unreachable-1", TimeSpan.FromMinutes(1), TestCancellationToken));
        await Assert.ThrowsAsync<JobStoreException>(() => store.DeleteAsync("unreachable-1", TestCancellationToken));

        // The failed schema creation is logged, and the calls right after it fail with its error rather than trying again.
        var warnings = Log.LogEntries.Where(e => e.LogLevel == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("job store")).ToList();
        Assert.Single(warnings);
        Assert.IsType<SqlException>(warnings[0].Exception);
    }

    [Fact]
    public async Task Create_InsideATransactionScope_IsStoredOnlyWhenTheTransactionCommits()
    {
        var committed = NewJob();
        var rolledBack = NewJob(committed.Name);
        await Store.GetAsync("warm-up", TestCancellationToken);

        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync(TestCancellationToken);
            await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken))
            {
                using (new SqlServerTransactionScope(transaction))
                    Assert.Equal(committed.Id, await Store.CreateAsync(committed, TestCancellationToken));

                Assert.Null(await Store.ClaimOneAsync(Claim(committed.Name), TestCancellationToken));
                await transaction.CommitAsync(TestCancellationToken);
            }

            await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken))
            {
                using (new SqlServerTransactionScope(transaction))
                    Assert.Equal(rolledBack.Id, await Store.CreateAsync(rolledBack, TimeSpan.Zero, TestCancellationToken));

                await transaction.RollbackAsync(TestCancellationToken);
            }
        }

        Assert.Equal(committed.Id, (await Store.ClaimOneAsync(Claim(committed.Name), TestCancellationToken))?.Id);
        Assert.Null(await Store.GetAsync(rolledBack.Id, TestCancellationToken));
        Assert.Null(await Store.ClaimOneAsync(Claim(committed.Name), TestCancellationToken));
    }

    [Fact]
    public async Task Create_ThroughAConnectionOpenedInAnAmbientTransactionScope_JoinsIt()
    {
        var committed = NewJob();
        var rolledBack = NewJob(committed.Name);
        foreach (var (job, complete) in new[] { (committed, true), (rolledBack, false) })
        {
            using var ambient = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            await using (var connection = new SqlConnection(ConnectionString))
            {
                await connection.OpenAsync(TestCancellationToken);
                using (new SqlServerTransactionScope(connection))
                    Assert.Equal(job.Id, await Store.CreateAsync(job, TestCancellationToken));
            }

            if (complete)
                ambient.Complete();
        }

        Assert.Equal(committed.Id, (await Store.GetAsync(committed.Id, TestCancellationToken))?.Id);
        Assert.Null(await Store.GetAsync(rolledBack.Id, TestCancellationToken));
    }

    [Fact]
    public async Task Create_InsideAnOpenTransaction_DoesNotBlockOtherCreatesOrClaims()
    {
        // Arrange: an empty table, where a key-range lock would cover most of the key space.
        IJobStore store = new SqlServerJobStore(ConnectionString, new SqlServerJobStoreOptions { Schema = "nc2_" + Guid.NewGuid().ToString("N")[..8] });
        await store.GetAsync("warm-up", TestCancellationToken);
        string suffix = Guid.NewGuid().ToString("N")[..8];
        var due = NewJob("due-" + suffix) with { Id = "m-" + suffix };
        Assert.Equal(due.Id, await store.CreateAsync(due, TestCancellationToken));
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken);
        using (new SqlServerTransactionScope(transaction))
        {
            Assert.NotNull(await store.CreateAsync(NewJob("in-tx") with { Id = "l-" + suffix }, TestCancellationToken));
            Assert.NotNull(await store.CreateAsync(NewJob("in-tx") with { DeduplicationKey = "key-m-" + suffix }, TestCancellationToken));
        }

        // Act and assert: while the transaction is open, other creates and the claim of a job next to its row go ahead.
        var others = Enumerable.Range(0, 5).Select(_ => store.CreateAsync(NewJob("other"), TestCancellationToken))
            .Append(store.CreateAsync(NewJob("in-tx") with { DeduplicationKey = "key-z-" + suffix }, TestCancellationToken));
        var created = await Task.WhenAll(others).WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken);
        Assert.All(created, Assert.NotNull);
        var claimed = await store.ClaimAsync(Claim(due.Name), 1, TestCancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken);
        Assert.Equal(due.Id, Assert.Single(claimed).Id);
        await transaction.CommitAsync(TestCancellationToken);
    }

    [Fact]
    public async Task Create_OfADuplicateInsideATransactionScope_LeavesTheTransactionUsable()
    {
        var job = NewJob();
        var deduplicated = NewJob(job.Name) with { DeduplicationKey = "dup-" + Guid.NewGuid().ToString("N") };
        var after = NewJob(job.Name);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken))
        {
            using (new SqlServerTransactionScope(transaction))
            {
                Assert.Equal(job.Id, await Store.CreateAsync(job, TestCancellationToken));
                Assert.Null(await Store.CreateAsync(job, TestCancellationToken));
                Assert.Equal(deduplicated.Id, await Store.CreateAsync(deduplicated, TestCancellationToken));
                Assert.Equal(deduplicated.Id, await Store.CreateAsync(NewJob(job.Name) with { DeduplicationKey = deduplicated.DeduplicationKey }, TestCancellationToken));
                Assert.Equal(after.Id, await Store.CreateAsync(after, TestCancellationToken));
            }

            await transaction.CommitAsync(TestCancellationToken);
        }

        Assert.Equal(3, await Store.CountAsync(JobState.Queued, job.Name, TestCancellationToken));
    }

    [Fact]
    public async Task Reads_WhileAnAppTransactionHoldsANewJob_DoNotWaitForIt()
    {
        // Arrange: a keyed job in an open transaction, and committed jobs of the same key and of another name.
        string keyed = NewName(), plain = NewName();
        var uncommitted = NewJob(keyed) with { ConcurrencyKey = "customer-1" };
        var next = NewJob(keyed) with { ConcurrencyKey = "customer-1", AvailableAt = uncommitted.AvailableAt.AddSeconds(1) };
        var other = NewJob(plain);
        await Store.GetAsync("warm-up", TestCancellationToken);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken);
        using (new SqlServerTransactionScope(transaction))
            await Store.CreateAsync(uncommitted, TestCancellationToken);
        await Store.CreateAsync(next, TestCancellationToken);
        await Store.CreateAsync(other, TestCancellationToken);
        var timeout = TimeSpan.FromSeconds(3);

        // Act and assert: the uncommitted job isn't there yet, and nothing waits for its transaction.
        var claimed = await Store.ClaimAsync(Claim(keyed, plain), 10, TestCancellationToken).WaitAsync(timeout, TestCancellationToken);
        Assert.Equal(new[] { next.Id, other.Id }.Order(StringComparer.Ordinal), claimed.Select(j => j.Id).Order(StringComparer.Ordinal));
        Assert.Equal(1, await Store.CountAsync(JobState.Running, keyed, TestCancellationToken).WaitAsync(timeout, TestCancellationToken));
        Assert.Equal(0, await Store.CountAsync(JobState.Queued, keyed, TestCancellationToken).WaitAsync(timeout, TestCancellationToken));
        Assert.Null(await Store.GetAsync(uncommitted.Id, TestCancellationToken).WaitAsync(timeout, TestCancellationToken));
        Assert.Equal(next.Id, (await Store.GetAsync(next.Id, TestCancellationToken).WaitAsync(timeout, TestCancellationToken))?.Id);
        Assert.Equal([next.Id], (await Store.QueryAsync(new JobQuery { Name = keyed }, TestCancellationToken).WaitAsync(timeout, TestCancellationToken)).Jobs.Select(j => j.Id));

        await transaction.CommitAsync(TestCancellationToken);
        Assert.Equal(uncommitted.Id, (await Store.GetAsync(uncommitted.Id, TestCancellationToken))?.Id);
    }

    [Fact]
    public async Task SubscribeToWork_WhenAnotherProcessCreatesAJob_CallsBackOnceItIsCommittedAndDue()
    {
        // Arrange: the store of another process, and a subscription whose worker found nothing to claim.
        string name = NewName();
        IJobStore other = new SqlServerJobStore(ConnectionString);
        using var signal = new SemaphoreSlim(0);
        Assert.Empty(await Store.ClaimAsync(Claim(name), 10, TestCancellationToken));
        await using var subscription = await Store.SubscribeToWorkAsync([name], () => signal.Release(), TestCancellationToken);
        Assert.NotNull(subscription);
        await other.CreateAsync(NewJob(NewName()), TimeSpan.Zero, TestCancellationToken);
        var timeout = TimeSpan.FromSeconds(5);

        // Act and assert: a delayed job, or one of another name, doesn't call back; a due one does.
        await other.CreateAsync(NewJob(name), TimeSpan.FromMinutes(5), TestCancellationToken);
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(300), TestCancellationToken), "A call for a delayed job or another name.");
        await other.CreateAsync(NewJob(name), TimeSpan.Zero, TestCancellationToken);
        Assert.True(await signal.WaitAsync(timeout, TestCancellationToken), "No call when another process created a due job.");

        // A job created in an open transaction calls back once it commits, without the watch waiting for the transaction.
        Assert.Single(await Store.ClaimAsync(Claim(name), 10, TestCancellationToken));
        Assert.Empty(await Store.ClaimAsync(Claim(name), 10, TestCancellationToken));
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken);
        using (new SqlServerTransactionScope(transaction))
            await other.CreateAsync(NewJob(name), TimeSpan.Zero, TestCancellationToken);
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(300), TestCancellationToken), "A call before the transaction committed.");
        await transaction.CommitAsync(TestCancellationToken);
        Assert.True(await signal.WaitAsync(timeout, TestCancellationToken), "No call when the transaction committed.");
    }

    [Fact]
    public async Task SubscribeToWork_WithWatchForNewJobsOff_ReturnsNoSubscription()
    {
        IJobStore store = new SqlServerJobStore(ConnectionString, new SqlServerJobStoreOptions { WatchForNewJobs = false });
        Assert.Null(await store.SubscribeToWorkAsync([NewName()], () => { }, TestCancellationToken));
    }

    [Fact]
    public async Task CompleteBatch_WhileAnotherRunningJobIsLocked_DoesNotWaitForIt()
    {
        // Arrange: a store of its own, so its statements are compiled for a table of many queued jobs and a few running
        // ones; one running job is locked by an open transaction, as a concurrent claim or completion holds it.
        string schema = "jobs_" + Guid.NewGuid().ToString("N")[..8];
        IJobStore store = new SqlServerJobStore(ConnectionString, new SqlServerJobStoreOptions { Schema = schema });
        string name = NewName();
        try
        {
            var jobs = Enumerable.Range(0, 20).Select(_ => NewJob(name)).ToList();
            foreach (var job in jobs)
                await store.CreateAsync(job, TestCancellationToken);
            await ExecuteAsync($"""
                INSERT INTO [{schema}].[jobs] (id, name, state, deduplication_active, attempt, created_at, available_at, scheduled_for, updated_at, cancellation_requested, due_at, waiting)
                SELECT CONCAT(N'backlog-', n), N'backlog', 0, 0, 0, SYSUTCDATETIME(), DATEADD(day, 1, SYSUTCDATETIME()), SYSUTCDATETIME(), SYSUTCDATETIME(), 0, DATEADD(day, 1, SYSUTCDATETIME()), 0
                FROM (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) numbers;
                UPDATE STATISTICS [{schema}].[jobs] WITH FULLSCAN;
                """);
            var claimed = await store.ClaimAsync(Claim(name), jobs.Count, TestCancellationToken);
            Assert.Equal(jobs.Count, claimed.Count);

            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync(TestCancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken);
            await using (var command = new SqlCommand($"UPDATE [{schema}].[jobs] SET progress = 7 WHERE id = @id", connection, transaction))
            {
                command.Parameters.AddWithValue("@id", claimed[0].Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(TestCancellationToken));
            }

            // Act: completed together, so all but the first share one batch.
            var completions = claimed.Skip(1).Select(j => store.CompleteAsync(j.Id, j.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), TestCancellationToken)).ToList();
            var completed = await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken);

            // Assert
            Assert.All(completed, Assert.True);
            await transaction.RollbackAsync(TestCancellationToken);
            Assert.Equal(1, await store.CountAsync(JobState.Running, name, TestCancellationToken));
        }
        finally
        {
            await ExecuteAsync($"DROP TABLE IF EXISTS [{schema}].[jobs]; DROP TABLE IF EXISTS [{schema}].[job_keys]; DROP SCHEMA IF EXISTS [{schema}];");
        }
    }

    [Fact]
    public async Task ClaimBatch_OfKeyedJobsFromManyWorkers_NeverDeadlocks()
    {
        // Arrange: many keys, so concurrent claims meet the same key rows in different orders.
        string name = NewName();
        const int Keys = 40, PerKey = 5;
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        int index = 0;
        foreach (int round in Enumerable.Range(0, PerKey))
        {
            foreach (int key in Enumerable.Range(0, Keys).OrderBy(_ => Random.Shared.Next()))
                await Store.CreateAsync(NewJob(name) with { ConcurrencyKey = $"key-{key}", AvailableAt = start.AddMilliseconds(index++) }, TestCancellationToken);
        }

        // Act
        int completed = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var claim = Claim(name) with { WorkerId = $"worker-{worker}" };
            while (Volatile.Read(ref completed) < Keys * PerKey && DateTime.UtcNow < deadline)
            {
                var jobs = await Store.ClaimAsync(claim, 10, TestCancellationToken);
                foreach (var job in jobs)
                {
                    Assert.True(await Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Succeeded(TimeSpan.Zero), TestCancellationToken));
                    Interlocked.Increment(ref completed);
                }
            }
        }, TestCancellationToken)));

        // Assert
        Assert.Equal(Keys * PerKey, completed);
    }

    [Fact]
    public async Task Create_InsideATransactionScopeOnAnotherDatabase_Throws()
    {
        string other = await SqlServerTestDatabase.GetAsync("_other");
        await using var connection = new SqlConnection(other);
        await connection.OpenAsync(TestCancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken);
        using var scope = new SqlServerTransactionScope(transaction);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Store.CreateAsync(NewJob(), TestCancellationToken));
        Assert.Contains("database", ex.Message);
    }

    [Fact]
    public async Task GetSchemaScript_CreatesTheTablesInTheGivenSchema_AndRunsAgainWithoutChanges()
    {
        string schema = "jobs_" + Guid.NewGuid().ToString("N")[..8];
        var options = new SqlServerJobStoreOptions { Schema = schema, CreateSchema = false };
        string script = SqlServerJobStore.GetSchemaScript(options);
        IJobStore store = new SqlServerJobStore(ConnectionString, options);
        var job = NewJob();

        var missing = await Assert.ThrowsAsync<JobStoreException>(() => store.CreateAsync(job, TestCancellationToken));
        Assert.Contains("Invalid object name", missing.Message);

        // As sqlcmd runs it, with QUOTED_IDENTIFIER off, which filtered indexes don't allow; then again after losing an index.
        await ExecuteAsync(script, quotedIdentifier: false);
        int indexes = await CountIndexesAsync(schema);
        await ExecuteAsync($"DROP INDEX [IX_jobs_due] ON [{schema}].[jobs];");
        await ExecuteAsync(script, quotedIdentifier: false);
        Assert.Equal(indexes, await CountIndexesAsync(schema));
        Assert.True(indexes >= 8, $"Only {indexes} indexes were created.");
        Assert.Equal(job.Id, await store.CreateAsync(job, TestCancellationToken));
        Assert.Equal(job.Id, (await store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))?.Id);
        Assert.Null(await Store.GetAsync(job.Id, TestCancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("dbo]; DROP TABLE x; --")]
    [InlineData("1jobs")]
    public void Constructor_WithAnInvalidSchema_Throws(string schema)
    {
        Assert.ThrowsAny<ArgumentException>(() => new SqlServerJobStore(ConnectionString, new SqlServerJobStoreOptions { Schema = schema }));
    }

    [Fact]
    public async Task Create_WithAnIdNameOrKeyLongerThanTheColumns_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.CreateAsync(NewJob() with { Id = new string('i', 451) }, TestCancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.CreateAsync(NewJob(new string('n', 201)), TestCancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.CreateAsync(NewJob() with { ConcurrencyKey = new string('k', 401) }, TestCancellationToken));
        Assert.Null(await Store.GetAsync(new string('i', 451), TestCancellationToken));
    }

    [Fact]
    public async Task IdsNamesAndKeys_DifferingOnlyInCase_AreDistinct()
    {
        string name = NewName();
        var lower = NewJob(name) with { Id = "case-" + Guid.NewGuid().ToString("N"), DeduplicationKey = "key" };
        var upper = NewJob(name) with { Id = lower.Id.ToUpperInvariant(), DeduplicationKey = "KEY" };

        Assert.Equal(lower.Id, await Store.CreateAsync(lower, TestCancellationToken));
        Assert.Equal(upper.Id, await Store.CreateAsync(upper, TestCancellationToken));
        Assert.Null(await Store.ClaimOneAsync(Claim(name.ToUpperInvariant()), TestCancellationToken));
        Assert.Equal(2, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
    }

    [Fact]
    public async Task Sweep_DeletesFinishedJobsWhoseRetentionRanOut()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;
        Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Failed(TimeSpan.FromMilliseconds(200), "failed"), TestCancellationToken));
        Assert.Equal(1, await CountRowsAsync(job.Id));

        // Claims and queries start a sweep at most once a second; the expired row is deleted, not only hidden.
        await WaitUntilAsync(async () =>
        {
            await Store.QueryAsync(new JobQuery { Name = job.Name }, TestCancellationToken);
            return await CountRowsAsync(job.Id) == 0;
        });
    }

    private async Task<int> CountRowsAsync(string jobId)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM foundatio.jobs WHERE id = @id";
        command.Parameters.AddWithValue("@id", jobId);
        return (int)(await command.ExecuteScalarAsync(TestCancellationToken))!;
    }

    private async Task<int> CountIndexesAsync(string schema)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.indexes WHERE object_id IN (OBJECT_ID(@jobs), OBJECT_ID(@keys)) AND name IS NOT NULL";
        command.Parameters.AddWithValue("@jobs", schema + ".jobs");
        command.Parameters.AddWithValue("@keys", schema + ".job_keys");
        return (int)(await command.ExecuteScalarAsync(TestCancellationToken))!;
    }

    private async Task ExecuteAsync(string sql, bool quotedIdentifier = true)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var command = connection.CreateCommand();
        if (!quotedIdentifier)
        {
            command.CommandText = "SET QUOTED_IDENTIFIER OFF;";
            await command.ExecuteNonQueryAsync(TestCancellationToken);
        }

        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestCancellationToken);
    }
}

/// <summary>
/// The suite again on a database with READ_COMMITTED_SNAPSHOT on, as Azure SQL databases have by default, where plain
/// reads see the last committed version instead of waiting for locks.
/// </summary>
public class SqlServerJobStoreSnapshotIsolationTests(ITestOutputHelper output) : SqlServerJobStoreTests(output)
{
    protected override Task<string> GetDatabaseAsync() => SqlServerTestDatabase.GetAsync("_rcsi", snapshot: true);
}
