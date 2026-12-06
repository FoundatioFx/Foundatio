using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.SqlServer;
using Foundatio.SqlServer.Utility;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Jobs.Store;

/// <summary>
/// A job store on SQL Server (2016 or later, or Azure SQL), so jobs live in the database the rest of an app's durable
/// state does. Each job is a row of the <c>jobs</c> table. Claims read due jobs with <c>UPDLOCK, READPAST</c>, so
/// workers never wait for each other's claims, and every time ("now", lease expiry, availability, retention) comes from
/// the database's clock (<c>SYSUTCDATETIME()</c>), so workers with skewed clocks agree.
/// </summary>
/// <remarks>
/// <para>
/// A due job whose concurrency key another job holds is set aside (its due time cleared) rather than scanned past on
/// every claim, and the job holding the key makes the next one due again when it releases it; held keys live in the
/// <c>job_keys</c> table. A deduplication key is a filtered unique index, so concurrent creates with one key create one
/// job. Claims and queries start deleting jobs whose retention has run out, a few batches about once a second, without
/// waiting for it; reads never return them.
/// </para>
/// <para>
/// Ids, job names and keys compare case-sensitively, by code point, whatever the database's collation. Ids are at most
/// 450 characters, names 200 and keys 400. Open a <see cref="SqlServerTransactionScope"/> to create jobs in your own
/// transaction. The tables are created on first use unless <see cref="SqlServerJobStoreOptions.CreateSchema"/> is false;
/// <see cref="GetSchemaScript"/> returns the script for migrations.
/// </para>
/// </remarks>
public sealed class SqlServerJobStore : IJobStore, ITransactionalScopeParticipant
{
    internal const int MaxIdLength = 450;
    internal const int MaxNameLength = 200;
    internal const int MaxKeyLength = 400;
    private const int MaxClaimBatch = 100;
    private const int ClaimSlack = 16;
    private const int ReadLockTimeoutMilliseconds = 500;
    private const int SweepBatchSize = 500;
    private const int MaxSweepBatches = 10;
    private const string Columns = "id, name, state, payload, correlation_id, schedule_name, concurrency_key, deduplication_key, headers, attempt, created_at, available_at, scheduled_for, retain_until, updated_at, started_at, completed_at, progress, message, error, cancellation_requested, worker_id, claim_token, lease_expires_at";
    private static readonly string AllStates = String.Join(", ", Enum.GetValues<JobState>().Select(s => (byte)s));
    private static readonly long SweepIntervalMilliseconds = (long)TimeSpan.FromSeconds(1).TotalMilliseconds;
    private static readonly TimeSpan SweepTimeBudget = TimeSpan.FromMilliseconds(500);
    private static readonly long SweepWarningIntervalMilliseconds = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;

    private readonly SqlServerDatabase _database;
    private readonly ILogger _logger;
    private readonly string _jobs;
    private readonly string _keys;
    private readonly string _createSql;
    private readonly string _claimSql;
    private readonly string _keyedClaimSql;
    private readonly string _renewSql;
    private readonly string _progressSql;
    private readonly string _completeSql;
    private readonly string _cancelSql;
    private readonly string _deleteSql;
    private readonly string _sweepSql;
    private readonly string _completeBatchSql;
    private readonly string _keyedCompleteBatchSql;
    private readonly SettlementBatcher<Completion> _completions;
    private readonly object _sweepLock = new();
    private Task _sweep = Task.CompletedTask;
    private long _nextSweep;
    private long _nextSweepWarning;
    private readonly bool _watchForNewJobs;
    private readonly ConcurrentDictionary<WorkSubscription, byte> _subscriptions = new();
    // Whether the last claim found nothing, so workers wait for work and new jobs are worth watching for.
    private volatile bool _claimsIdle = true;

    /// <summary>Whether a job created now is written in <paramref name="scope"/>'s transaction: in any <see cref="SqlServerTransactionScope"/>.</summary>
    bool ITransactionalScopeParticipant.CanJoin(TransactionalScope scope) => scope is SqlServerTransactionScope;

    /// <summary>Creates a store on the database <paramref name="connectionString"/> names.</summary>
    /// <exception cref="ArgumentException">The connection string or <see cref="SqlServerJobStoreOptions.Schema"/> is not valid.</exception>
    public SqlServerJobStore(string connectionString, SqlServerJobStoreOptions? options = null)
    {
        options ??= new SqlServerJobStoreOptions();
        SqlServerDatabase.ValidateSchema(options.Schema);
        _logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger<SqlServerJobStore>();
        _database = new SqlServerDatabase(connectionString, options.Schema, "job store", options.CreateSchema ? GetSchemaScript(options) : null, _logger);
        _jobs = _database.Table("jobs");
        _keys = _database.Table("job_keys");
        _watchForNewJobs = options.WatchForNewJobs;

        const string Now = "DECLARE @now datetime2(7) = SYSUTCDATETIME();\n";
        string unparkNext = $"""
            ;WITH next AS (SELECT TOP (1) due_at, waiting, available_at FROM {_jobs} WITH (UPDLOCK, ROWLOCK, INDEX([IX_jobs_waiting]))
                WHERE name = @name AND concurrency_key = @key AND waiting = 1 ORDER BY available_at, seq)
            UPDATE next SET waiting = 0, due_at = available_at;
            """;

        // No existence checks before the insert: a check with HOLDLOCK would keep a key-range lock, beyond the row, for as
        // long as a caller's transaction stays open, blocking other creates and hiding the next job from claims. The
        // primary key and the deduplication index decide instead; with XACT_ABORT off, a duplicate key ends only its
        // statement, so the caller's transaction stays usable. Any other error rolls the caller's transaction back.
        _createSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT OFF;
            {Now}DECLARE @available datetime2(7) = CASE WHEN @after_us IS NULL THEN @available_at ELSE {AddMicroseconds("@now", "@after_us")} END;
            DECLARE @result nvarchar(450), @done bit = 0, @attempt int = 0;
            BEGIN TRY
                DELETE FROM {_jobs} WHERE id = @id AND expires_at <= @now;
                WHILE @done = 0
                BEGIN
                    SET @attempt += 1;
                    BEGIN TRY
                        INSERT INTO {_jobs} (id, name, state, payload, correlation_id, schedule_name, concurrency_key, deduplication_key, deduplication_active,
                            headers, attempt, created_at, available_at, scheduled_for, retain_until, updated_at, started_at, completed_at, progress, message, error,
                            cancellation_requested, due_at, waiting)
                        VALUES (@id, @name, 0, @payload, @correlation_id, @schedule_name, @concurrency_key, @deduplication_key, CASE WHEN @deduplication_key IS NULL THEN 0 ELSE 1 END,
                            @headers, 0, @created_at, @available, ISNULL(@scheduled_for, @available), @retain_until, @now, @started_at, @completed_at, @progress, @message, @error,
                            @cancellation_requested, @available, 0);
                        SELECT @result = @id, @done = 1;
                    END TRY
                    BEGIN CATCH
                        IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 OR @attempt >= 5 THROW;
                        -- The id exists (null), or another job holds the deduplication key (its id). Neither may be gone
                        -- again by now, in which case the insert is tried once more.
                        IF EXISTS (SELECT 1 FROM {_jobs} WHERE id = @id)
                            SET @done = 1;
                        ELSE IF @deduplication_key IS NOT NULL
                            SELECT @result = id, @done = 1 FROM {_jobs} WITH (INDEX([UX_jobs_deduplication]))
                            WHERE name = @name AND deduplication_key = @deduplication_key AND deduplication_active = 1;
                    END CATCH
                END
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK;
                THROW;
            END CATCH
            SELECT @result;
            """;

        string claimRequest = "OPENJSON(@request) WITH (name nvarchar(200) '$.n', most int '$.m') n";
        string claimUpdate = $"""
            state = 1, attempt = j.attempt + 1, claim_token = LOWER(REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N'')),
                worker_id = @worker_id, lease_expires_at = @lease_expires, due_at = @lease_expires,
                started_at = ISNULL(j.started_at, @now), updated_at = @now, deduplication_active = 0
            """;
        string claimOutput = String.Join(", ", Columns.Split(", ").Select(c => "inserted." + c));
        _claimSql = SqlServerDatabase.Background + $"""
            SET NOCOUNT ON; SET XACT_ABORT ON; SET DEADLOCK_PRIORITY LOW;
            {Now}DECLARE @lease_expires datetime2(7) = {AddMicroseconds("@now", "@lease_us")};

            -- When none of the names has a due job with a concurrency key, as for most jobs, one statement claims them. The
            -- keyed index holds only due jobs that have a key, so the check is a seek that finds nothing.
            DECLARE @keyed bit = 0;
            SELECT @keyed = 1 WHERE EXISTS (
                SELECT 1 FROM {claimRequest} CROSS APPLY (
                    SELECT TOP (1) j.seq FROM {_jobs} j WITH (READPAST, INDEX([IX_jobs_key_due]))
                    WHERE j.name = n.name COLLATE Latin1_General_100_BIN2 AND j.concurrency_key IS NOT NULL AND j.due_at IS NOT NULL AND j.due_at <= @now) j
                WHERE n.most > 0) OPTION (KEEPFIXED PLAN);
            IF @keyed = 0
            BEGIN
                WITH picked AS (
                    SELECT TOP (@max) j.* FROM {claimRequest} CROSS APPLY (
                        SELECT TOP (CASE WHEN n.most <= 0 THEN 0 ELSE n.most END) j.*
                        FROM {_jobs} j WITH (UPDLOCK, ROWLOCK, READPAST, INDEX([IX_jobs_due]))
                        WHERE j.name = n.name COLLATE Latin1_General_100_BIN2 AND j.due_at IS NOT NULL AND j.due_at <= @now AND j.concurrency_key IS NULL
                        ORDER BY j.due_at, j.seq) j
                    ORDER BY j.due_at, j.seq)
                UPDATE picked SET {claimUpdate.Replace("j.", "", StringComparison.Ordinal)}
                OUTPUT {claimOutput}, deleted.due_at, inserted.seq
                OPTION (KEEPFIXED PLAN);
                RETURN;
            END

            -- The keyed path declares table variables, each of which costs a claim about half a millisecond even when it isn't
            -- reached, so it runs as a batch of its own.
            EXEC sp_executesql @keyed_sql, N'@request nvarchar(max), @max int, @worker_id nvarchar(max), @now datetime2(7), @lease_expires datetime2(7)',
                @request, @max, @worker_id, @now, @lease_expires;
            """;
        _keyedClaimSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON; SET DEADLOCK_PRIORITY LOW;
            DECLARE @names TABLE (name nvarchar(200) {SqlServerDatabase.Ordinal} PRIMARY KEY, most int NOT NULL);
            DECLARE @c TABLE (
                seq bigint NOT NULL PRIMARY KEY,
                id nvarchar(450) {SqlServerDatabase.Ordinal} NOT NULL,
                name nvarchar(200) {SqlServerDatabase.Ordinal} NOT NULL,
                concurrency_key nvarchar(400) {SqlServerDatabase.Ordinal} NULL,
                due_at datetime2(7) NOT NULL,
                queued bit NOT NULL,
                holder nvarchar(450) {SqlServerDatabase.Ordinal} NULL,
                first_of_key bit NOT NULL DEFAULT 0,
                behind bit NOT NULL DEFAULT 0,
                park bit NOT NULL DEFAULT 0,
                pick bit NOT NULL DEFAULT 0);
            DECLARE @round int = 0, @parked int = 1, @locked nvarchar(200) = N'', @resource nvarchar(255), @lock_result int;
            INSERT INTO @names (name, most) SELECT name, most FROM {claimRequest} WHERE most > 0;

            BEGIN TRAN;
            -- Claims of a name's keyed jobs take turns, each holding the name's application lock until it commits, so two
            -- never lock job_keys rows in opposite orders and deadlock. Names are locked in one order, by code point.
            WHILE 1 = 1
            BEGIN
                SELECT TOP (1) @locked = name FROM @names WHERE name > @locked ORDER BY name;
                IF @@ROWCOUNT = 0 BREAK;
                SET @resource = N'foundatio:jobs:{_database.Schema}:' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', @locked), 2);
                EXEC @lock_result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
                IF @lock_result < 0 THROW 50001, N'Timed out waiting for another claim of the same job name.', 1;
            END

            -- Take the jobs due longest of each name, skipping those other claims hold, and set aside the queued ones whose
            -- concurrency key another job holds, looking again past them until none is left among the candidates.
            WHILE @parked > 0 AND @round < 10
            BEGIN
                SET @round += 1;
                DELETE FROM @c;
                INSERT INTO @c (id, name, concurrency_key, due_at, seq, queued)
                SELECT j.id, j.name, j.concurrency_key, j.due_at, j.seq, CASE WHEN j.state = 0 THEN 1 ELSE 0 END
                FROM @names n CROSS APPLY (
                    SELECT TOP (CASE WHEN n.most <= 0 THEN 0 WHEN n.most < @max THEN n.most + {ClaimSlack} ELSE @max + {ClaimSlack} END)
                        j.id, j.name, j.concurrency_key, j.due_at, j.seq, j.state
                    FROM {_jobs} j WITH (UPDLOCK, ROWLOCK, READPAST, INDEX([IX_jobs_due]))
                    WHERE j.name = n.name AND j.due_at IS NOT NULL AND j.due_at <= @now
                    ORDER BY j.due_at, j.seq) j OPTION (KEEPFIXED PLAN);

                UPDATE c SET holder = k.job_id
                FROM @c c JOIN {_keys} k WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON k.name = c.name AND k.concurrency_key = c.concurrency_key OPTION (KEEPFIXED PLAN);

                UPDATE @c SET park = 1 WHERE queued = 1 AND holder IS NOT NULL AND holder <> id;
                UPDATE j SET due_at = NULL, waiting = 1 FROM @c c JOIN {_jobs} j WITH (FORCESEEK) ON j.seq = c.seq WHERE c.park = 1 OPTION (KEEPFIXED PLAN);
                SET @parked = @@ROWCOUNT;
            END

            -- Of a free key's jobs, only the one due longest may run, and only when no queued job of the key due before it
            -- is outside the candidates. Rows other transactions hold are skipped: a job a caller's open transaction
            -- creates isn't there until it commits.
            UPDATE c SET first_of_key = 1 FROM @c c
            WHERE c.park = 0 AND c.concurrency_key IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM @c o WHERE o.park = 0 AND o.name = c.name AND o.concurrency_key = c.concurrency_key
                    AND (o.due_at < c.due_at OR (o.due_at = c.due_at AND o.seq < c.seq)));

            UPDATE c SET behind = 1 FROM @c c
            WHERE c.first_of_key = 1 AND c.queued = 1 AND c.holder IS NULL AND EXISTS (
                SELECT 1 FROM {_jobs} e WITH (READPAST, INDEX([IX_jobs_key_due]))
                WHERE e.name = c.name AND e.concurrency_key IS NOT NULL AND e.concurrency_key = c.concurrency_key AND e.due_at IS NOT NULL
                    AND (e.due_at < c.due_at OR (e.due_at = c.due_at AND e.seq < c.seq)) AND e.state = 0) OPTION (KEEPFIXED PLAN);

            WITH eligible AS (
                SELECT c.seq, c.due_at, n.most, ROW_NUMBER() OVER (PARTITION BY c.name ORDER BY c.due_at, c.seq) AS name_rank
                FROM @c c JOIN @names n ON n.name = c.name
                WHERE c.park = 0 AND (c.concurrency_key IS NULL OR c.holder = c.id OR (c.holder IS NULL AND c.first_of_key = 1 AND c.behind = 0))),
            ranked AS (SELECT seq, ROW_NUMBER() OVER (ORDER BY due_at, seq) AS batch_rank FROM eligible WHERE name_rank <= most)
            UPDATE c SET pick = 1 FROM @c c JOIN ranked r ON r.seq = c.seq WHERE r.batch_rank <= @max;

            -- The other candidates of a key a picked job takes wait for it.
            UPDATE j SET due_at = NULL, waiting = 1 FROM @c c JOIN {_jobs} j WITH (FORCESEEK) ON j.seq = c.seq
            WHERE c.pick = 0 AND c.park = 0 AND c.queued = 1 AND c.concurrency_key IS NOT NULL
                AND EXISTS (SELECT 1 FROM @c p WHERE p.pick = 1 AND p.name = c.name AND p.concurrency_key = c.concurrency_key) OPTION (KEEPFIXED PLAN);

            INSERT INTO {_keys} (name, concurrency_key, job_id)
            SELECT name, concurrency_key, id FROM @c WHERE pick = 1 AND concurrency_key IS NOT NULL AND holder IS NULL;

            UPDATE j SET {claimUpdate}
            OUTPUT {claimOutput}, c.due_at, c.seq
            FROM @c c JOIN {_jobs} j WITH (FORCESEEK) ON j.seq = c.seq
            WHERE c.pick = 1 OPTION (KEEPFIXED PLAN);
            COMMIT;
            """;

        _renewSql = $"""
            SET NOCOUNT ON;
            {Now}DECLARE @lease_expires datetime2(7) = {AddMicroseconds("@now", "@lease_us")};
            UPDATE {_jobs} SET lease_expires_at = @lease_expires, due_at = @lease_expires, updated_at = @now
            OUTPUT inserted.cancellation_requested
            WHERE id = @id AND claim_token = @claim_token AND state = 1 OPTION (KEEPFIXED PLAN);
            """;

        _progressSql = $"""
            SET NOCOUNT ON;
            UPDATE {_jobs} SET progress = CASE WHEN @has_percent = 1 THEN @percent ELSE progress END,
                message = CASE WHEN @has_message = 1 THEN @message ELSE message END, updated_at = SYSUTCDATETIME()
            WHERE id = @id AND claim_token = @claim_token AND state = 1;
            SELECT @@ROWCOUNT;
            """;

        string expiresAt = $"CASE WHEN retain_until > {AddMicroseconds("@now", "@retain_us")} THEN retain_until ELSE {AddMicroseconds("@now", "@retain_us")} END";
        _completeSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            {Now}DECLARE @available datetime2(7) = {AddMicroseconds("@now", "@retry_us")};
            DECLARE @name nvarchar(200), @key nvarchar(400), @retain_until datetime2(7), @seq bigint;
            BEGIN TRAN;
            SELECT @seq = seq, @name = name, @key = concurrency_key, @retain_until = retain_until FROM {_jobs} WITH (UPDLOCK, ROWLOCK, FORCESEEK ([UX_jobs_id] (id)))
            WHERE id = @id AND claim_token = @claim_token AND state = 1 OPTION (KEEPFIXED PLAN);
            IF @@ROWCOUNT = 0
            BEGIN
                COMMIT;
                SELECT 0;
                RETURN;
            END
            -- A run that finishes with no retention left is deleted at once rather than left for the sweep.
            IF @state <> 0 AND @retain_us = 0 AND (@retain_until IS NULL OR @retain_until <= @now)
                DELETE FROM {_jobs} WHERE seq = @seq OPTION (KEEPFIXED PLAN);
            ELSE
            UPDATE {_jobs} SET state = @state, claim_token = NULL, worker_id = NULL, lease_expires_at = NULL, updated_at = @now,
                available_at = CASE WHEN @state = 0 THEN @available ELSE available_at END,
                due_at = CASE WHEN @state = 0 THEN @available ELSE NULL END,
                attempt = CASE WHEN @state = 0 AND @refund = 1 AND attempt > 0 THEN attempt - 1 ELSE attempt END,
                completed_at = CASE WHEN @state = 0 THEN completed_at ELSE @now END,
                expires_at = CASE WHEN @state = 0 THEN NULL ELSE {expiresAt} END,
                message = CASE WHEN @state <> 0 AND @has_message = 1 THEN @message ELSE message END,
                error = CASE WHEN @has_error = 1 THEN @error WHEN @state = 2 THEN NULL ELSE error END,
                payload = CASE WHEN @state = 2 THEN NULL ELSE payload END
            WHERE seq = @seq OPTION (KEEPFIXED PLAN);
            IF @key IS NOT NULL
            BEGIN
                DELETE FROM {_keys} WHERE name = @name AND concurrency_key = @key AND job_id = @id;
                IF @@ROWCOUNT > 0
                BEGIN
                    {unparkNext}
                END
            END
            COMMIT;
            SELECT 1;
            """;

        string batchRetry = AddMicroseconds("@now", "c.retry_us");
        string batchRetain = AddMicroseconds("@now", "c.retain_us");
        const string Ordinal = SqlServerDatabase.Ordinal;
        string completionsJson = "OPENJSON(@completions) WITH (id nvarchar(450) '$.i', claim_token nvarchar(64) '$.t', state tinyint '$.s', retry_us bigint '$.r', "
            + "retain_us bigint '$.k', refund bit '$.f', has_message bit '$.hm', message nvarchar(max) '$.m', has_error bit '$.he', error nvarchar(max) '$.e') c";
        string byId = $"JOIN {_jobs} j WITH (ROWLOCK, FORCESEEK ([UX_jobs_id] (id))) ON j.id = c.id COLLATE Latin1_General_100_BIN2";
        // Runs that hold a concurrency key, which must release it and make the next job of the key due, take the batch of
        // their own whose table variables cost the others half a millisecond each; a job's key never changes.
        _completeBatchSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            {Now}IF EXISTS (SELECT 1 FROM {completionsJson} {byId} WHERE j.concurrency_key IS NOT NULL)
            BEGIN
                EXEC sp_executesql @keyed_sql, N'@completions nvarchar(max), @now datetime2(7)', @completions, @now;
                RETURN;
            END
            BEGIN TRAN;
            DELETE j OUTPUT deleted.id
            FROM {completionsJson} {byId}
            WHERE j.claim_token = c.claim_token AND j.state = 1 AND c.state <> 0 AND c.retain_us = 0 AND (j.retain_until IS NULL OR j.retain_until <= @now)
            OPTION (KEEPFIXED PLAN);
            UPDATE j SET state = c.state, claim_token = NULL, worker_id = NULL, lease_expires_at = NULL, updated_at = @now,
                available_at = CASE WHEN c.state = 0 THEN {batchRetry} ELSE j.available_at END,
                due_at = CASE WHEN c.state = 0 THEN {batchRetry} ELSE NULL END,
                attempt = CASE WHEN c.state = 0 AND c.refund = 1 AND j.attempt > 0 THEN j.attempt - 1 ELSE j.attempt END,
                completed_at = CASE WHEN c.state = 0 THEN j.completed_at ELSE @now END,
                expires_at = CASE WHEN c.state = 0 THEN NULL WHEN j.retain_until > {batchRetain} THEN j.retain_until ELSE {batchRetain} END,
                message = CASE WHEN c.state <> 0 AND c.has_message = 1 THEN c.message ELSE j.message END,
                error = CASE WHEN c.has_error = 1 THEN c.error WHEN c.state = 2 THEN NULL ELSE j.error END,
                payload = CASE WHEN c.state = 2 THEN NULL ELSE j.payload END
            OUTPUT inserted.id
            FROM {completionsJson} {byId}
            WHERE j.claim_token = c.claim_token AND j.state = 1
            OPTION (KEEPFIXED PLAN);
            COMMIT;
            """;
        _keyedCompleteBatchSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            DECLARE @c TABLE (
                id nvarchar(450) {Ordinal} PRIMARY KEY, claim_token nvarchar(64) {Ordinal} NOT NULL, state tinyint NOT NULL, retry_us bigint NOT NULL,
                retain_us bigint NOT NULL, refund bit NOT NULL, has_message bit NOT NULL, message nvarchar(max) NULL, has_error bit NOT NULL, error nvarchar(max) NULL,
                done bit NOT NULL DEFAULT 0, remove bit NOT NULL DEFAULT 0, seq bigint NULL, name nvarchar(200) {Ordinal} NULL, concurrency_key nvarchar(400) {Ordinal} NULL);
            DECLARE @released TABLE (name nvarchar(200) {Ordinal}, concurrency_key nvarchar(400) {Ordinal});
            INSERT INTO @c (id, claim_token, state, retry_us, retain_us, refund, has_message, message, has_error, error)
            SELECT id, claim_token, state, retry_us, retain_us, refund, has_message, message, has_error, error
            FROM OPENJSON(@completions) WITH (id nvarchar(450) '$.i', claim_token nvarchar(64) '$.t', state tinyint '$.s', retry_us bigint '$.r',
                retain_us bigint '$.k', refund bit '$.f', has_message bit '$.hm', message nvarchar(max) '$.m', has_error bit '$.he', error nvarchar(max) '$.e');
            BEGIN TRAN;
            UPDATE c SET done = 1, seq = j.seq, name = j.name, concurrency_key = j.concurrency_key,
                remove = CASE WHEN c.state <> 0 AND c.retain_us = 0 AND (j.retain_until IS NULL OR j.retain_until <= @now) THEN 1 ELSE 0 END
            FROM @c c JOIN {_jobs} j WITH (UPDLOCK, ROWLOCK, FORCESEEK ([UX_jobs_id] (id))) ON j.id = c.id
            WHERE j.claim_token = c.claim_token AND j.state = 1 OPTION (KEEPFIXED PLAN);
            DELETE j FROM @c c JOIN {_jobs} j WITH (FORCESEEK) ON j.seq = c.seq WHERE c.done = 1 AND c.remove = 1 OPTION (KEEPFIXED PLAN);
            UPDATE j SET state = c.state, claim_token = NULL, worker_id = NULL, lease_expires_at = NULL, updated_at = @now,
                available_at = CASE WHEN c.state = 0 THEN {batchRetry} ELSE j.available_at END,
                due_at = CASE WHEN c.state = 0 THEN {batchRetry} ELSE NULL END,
                attempt = CASE WHEN c.state = 0 AND c.refund = 1 AND j.attempt > 0 THEN j.attempt - 1 ELSE j.attempt END,
                completed_at = CASE WHEN c.state = 0 THEN j.completed_at ELSE @now END,
                expires_at = CASE WHEN c.state = 0 THEN NULL WHEN j.retain_until > {batchRetain} THEN j.retain_until ELSE {batchRetain} END,
                message = CASE WHEN c.state <> 0 AND c.has_message = 1 THEN c.message ELSE j.message END,
                error = CASE WHEN c.has_error = 1 THEN c.error WHEN c.state = 2 THEN NULL ELSE j.error END,
                payload = CASE WHEN c.state = 2 THEN NULL ELSE j.payload END
            FROM @c c JOIN {_jobs} j WITH (FORCESEEK) ON j.seq = c.seq
            WHERE c.done = 1 AND c.remove = 0 OPTION (KEEPFIXED PLAN);
            IF EXISTS (SELECT 1 FROM @c WHERE done = 1 AND concurrency_key IS NOT NULL)
            BEGIN
                DELETE k OUTPUT deleted.name, deleted.concurrency_key INTO @released
                FROM @c c JOIN {_keys} k WITH (FORCESEEK) ON k.name = c.name AND k.concurrency_key = c.concurrency_key AND k.job_id = c.id
                WHERE c.done = 1;
                UPDATE j SET waiting = 0, due_at = j.available_at
                FROM @released r CROSS APPLY (
                    SELECT TOP (1) w.seq FROM {_jobs} w WITH (UPDLOCK, ROWLOCK, INDEX([IX_jobs_waiting]))
                    WHERE w.name = r.name AND w.concurrency_key = r.concurrency_key AND w.waiting = 1
                    ORDER BY w.available_at, w.seq) n
                JOIN {_jobs} j WITH (FORCESEEK) ON j.seq = n.seq;
            END
            COMMIT;
            SELECT id FROM @c WHERE done = 1;
            """;
        _completions = new SettlementBatcher<Completion>(MaxClaimBatch, CompleteBatchAsync);

        // A queued job leaving, which may be the one a released key made due, makes the next waiting job of its key due
        // when nothing holds the key; a running one releases its key.
        string releaseKey = $"""
            SELECT @state = state, @name = name, @key = concurrency_key, @was_waiting = waiting FROM @r;
            IF @key IS NOT NULL AND @state = 1
            BEGIN
                DELETE FROM {_keys} WHERE name = @name AND concurrency_key = @key AND job_id = @id;
                IF @@ROWCOUNT > 0
                BEGIN
                    {unparkNext}
                END
            END
            ELSE IF @key IS NOT NULL AND @state = 0 AND @was_waiting = 0 AND NOT EXISTS (SELECT 1 FROM {_keys} WHERE name = @name AND concurrency_key = @key)
            BEGIN
                {unparkNext}
            END
            """;

        const string Released = "DECLARE @state tinyint, @name nvarchar(200), @key nvarchar(400), @was_waiting bit;\n";
        _cancelSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            {Now}{Released}DECLARE @r TABLE (state tinyint, name nvarchar(200) {SqlServerDatabase.Ordinal}, concurrency_key nvarchar(400) {SqlServerDatabase.Ordinal}, waiting bit);
            BEGIN TRAN;
            UPDATE {_jobs} SET cancellation_requested = 1, updated_at = @now,
                state = CASE WHEN state = 0 THEN 4 ELSE state END,
                completed_at = CASE WHEN state = 0 THEN @now ELSE completed_at END,
                expires_at = CASE WHEN state = 0 THEN {expiresAt} ELSE expires_at END,
                due_at = CASE WHEN state = 0 THEN NULL ELSE due_at END,
                waiting = 0,
                deduplication_active = CASE WHEN state = 0 THEN 0 ELSE deduplication_active END
            OUTPUT deleted.state, inserted.name, inserted.concurrency_key, deleted.waiting INTO @r
            WHERE id = @id AND state IN (0, 1);
            IF NOT EXISTS (SELECT 1 FROM @r)
            BEGIN
                COMMIT;
                SELECT 0;
                RETURN;
            END
            IF EXISTS (SELECT 1 FROM @r WHERE state = 0)
            BEGIN
                {releaseKey}
            END
            COMMIT;
            SELECT 1;
            """;

        _deleteSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            {Now}{Released}DECLARE @r TABLE (state tinyint, name nvarchar(200) {SqlServerDatabase.Ordinal}, concurrency_key nvarchar(400) {SqlServerDatabase.Ordinal}, waiting bit, expires_at datetime2(7));
            BEGIN TRAN;
            DELETE FROM {_jobs} OUTPUT deleted.state, deleted.name, deleted.concurrency_key, deleted.waiting, deleted.expires_at INTO @r WHERE id = @id;
            IF EXISTS (SELECT 1 FROM @r)
            BEGIN
                {releaseKey}
            END
            COMMIT;
            SELECT CASE WHEN EXISTS (SELECT 1 FROM @r WHERE expires_at IS NULL OR expires_at > @now) THEN 1 ELSE 0 END;
            """;

        _sweepSql = SqlServerDatabase.Background + $"""
            SET DEADLOCK_PRIORITY LOW;
            WITH expired AS (
                SELECT TOP ({SweepBatchSize}) id FROM {_jobs} WITH (ROWLOCK, READPAST, INDEX([IX_jobs_expires]))
                WHERE expires_at IS NOT NULL AND expires_at <= SYSUTCDATETIME())
            DELETE FROM expired;
            """;
    }

    /// <summary>
    /// Returns the idempotent T-SQL that creates the store's schema, tables and indexes when they don't exist, for an
    /// app's migrations (with EF Core, <c>migrationBuilder.Sql(SqlServerJobStore.GetSchemaScript())</c>). It is one batch,
    /// without <c>GO</c>. Needs SQL Server 2016 or later (compatibility level 130).
    /// </summary>
    /// <param name="options">The options the store will use; only <see cref="SqlServerJobStoreOptions.Schema"/> matters.</param>
    public static string GetSchemaScript(SqlServerJobStoreOptions? options = null)
    {
        string schema = (options ?? new SqlServerJobStoreOptions()).Schema;
        SqlServerDatabase.ValidateSchema(schema);
        string jobs = $"{SqlServerDatabase.Quote(schema)}.[jobs]";
        string keys = $"{SqlServerDatabase.Quote(schema)}.[job_keys]";
        const string Ordinal = SqlServerDatabase.Ordinal;
        string Index(string index, string createIndex) => SqlServerDatabase.CreateIndexStatement(schema, "jobs", index, createIndex);
        return SqlServerDatabase.CreateSchemaStatement(schema) + $"""
            IF OBJECT_ID(N'{schema}.jobs', N'U') IS NULL
                CREATE TABLE {jobs} (
                    id nvarchar({MaxIdLength}) {Ordinal} NOT NULL,
                    name nvarchar({MaxNameLength}) {Ordinal} NOT NULL,
                    state tinyint NOT NULL,
                    payload varbinary(max) NULL,
                    correlation_id nvarchar(max) NULL,
                    schedule_name nvarchar(max) NULL,
                    concurrency_key nvarchar({MaxKeyLength}) {Ordinal} NULL,
                    deduplication_key nvarchar({MaxKeyLength}) {Ordinal} NULL,
                    deduplication_active bit NOT NULL,
                    headers nvarchar(max) NULL,
                    attempt int NOT NULL,
                    created_at datetime2(7) NOT NULL,
                    available_at datetime2(7) NOT NULL,
                    scheduled_for datetime2(7) NOT NULL,
                    retain_until datetime2(7) NULL,
                    updated_at datetime2(7) NOT NULL,
                    started_at datetime2(7) NULL,
                    completed_at datetime2(7) NULL,
                    progress int NULL,
                    message nvarchar(max) NULL,
                    error nvarchar(max) NULL,
                    cancellation_requested bit NOT NULL,
                    worker_id nvarchar(max) NULL,
                    claim_token nvarchar(64) {Ordinal} NULL,
                    lease_expires_at datetime2(7) NULL,
                    due_at datetime2(7) NULL,
                    waiting bit NOT NULL,
                    expires_at datetime2(7) NULL,
                    seq bigint IDENTITY(1, 1) NOT NULL,
                    CONSTRAINT [PK_jobs] PRIMARY KEY CLUSTERED (seq)
                );
            {Index("UX_jobs_id", $"CREATE UNIQUE INDEX [UX_jobs_id] ON {jobs} (id)")}
            {Index("IX_jobs_due", $"CREATE INDEX [IX_jobs_due] ON {jobs} (name, due_at, seq) INCLUDE (concurrency_key, state) WHERE due_at IS NOT NULL")}
            {Index("IX_jobs_key_due", $"CREATE INDEX [IX_jobs_key_due] ON {jobs} (name, concurrency_key, due_at, seq) INCLUDE (state) WHERE due_at IS NOT NULL AND concurrency_key IS NOT NULL")}
            {Index("IX_jobs_waiting", $"CREATE INDEX [IX_jobs_waiting] ON {jobs} (name, concurrency_key, available_at, seq) WHERE waiting = 1")}
            {Index("UX_jobs_deduplication", $"CREATE UNIQUE INDEX [UX_jobs_deduplication] ON {jobs} (name, deduplication_key) WHERE deduplication_active = 1")}
            {Index("IX_jobs_created", $"CREATE INDEX [IX_jobs_created] ON {jobs} (created_at DESC, seq DESC)")}
            {Index("IX_jobs_name_created", $"CREATE INDEX [IX_jobs_name_created] ON {jobs} (name, created_at DESC, seq DESC)")}
            {Index("IX_jobs_state_name_created", $"CREATE INDEX [IX_jobs_state_name_created] ON {jobs} (state, name, created_at DESC, seq DESC) INCLUDE (expires_at)")}
            {Index("IX_jobs_expires", $"CREATE INDEX [IX_jobs_expires] ON {jobs} (expires_at) WHERE expires_at IS NOT NULL")}
            IF OBJECT_ID(N'{schema}.job_keys', N'U') IS NULL
                CREATE TABLE {keys} (
                    name nvarchar({MaxNameLength}) {Ordinal} NOT NULL,
                    concurrency_key nvarchar({MaxKeyLength}) {Ordinal} NOT NULL,
                    job_id nvarchar({MaxIdLength}) {Ordinal} NOT NULL,
                    CONSTRAINT [PK_job_keys] PRIMARY KEY NONCLUSTERED (name, concurrency_key)
                );
            """;
    }

    /// <inheritdoc />
    async Task<string?> IJobStore.CreateAsync(JobInfo job, TimeSpan? availableAfter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ValidateText(job.Id, MaxIdLength, "job id");
        ValidateText(job.Name, MaxNameLength, "job name");
        ValidateLength(job.ConcurrencyKey, MaxKeyLength, "concurrency key");
        ValidateLength(job.DeduplicationKey, MaxKeyLength, "deduplication key");
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var lease = await _database.OpenForWriteAsync(cancellationToken).AnyContext();
            await using (lease.ConfigureAwait(false))
            {
                string? created = await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
                {
                    await using var command = SqlServerDatabase.Command(lease.Connection, _createSql, lease.Transaction);
                    var parameters = command.Parameters;
                    parameters.Add(Text("@id", job.Id, MaxIdLength));
                    parameters.Add(Text("@name", job.Name, MaxNameLength));
                    parameters.Add(new SqlParameter("@payload", SqlDbType.VarBinary, -1) { Value = ToArray(job.Payload) });
                    parameters.Add(Text("@correlation_id", job.CorrelationId));
                    parameters.Add(Text("@schedule_name", job.ScheduleName));
                    parameters.Add(Text("@concurrency_key", job.ConcurrencyKey, MaxKeyLength));
                    parameters.Add(Text("@deduplication_key", job.DeduplicationKey, MaxKeyLength));
                    parameters.Add(Text("@headers", HeaderJson.Write(job.Headers)));
                    parameters.Add(Time("@created_at", job.CreatedAt));
                    parameters.Add(Time("@available_at", job.AvailableAt));
                    parameters.Add(Time("@scheduled_for", job.ScheduledFor == default ? null : job.ScheduledFor));
                    parameters.Add(Time("@retain_until", job.RetainUntil));
                    parameters.Add(Time("@started_at", job.StartedAt));
                    parameters.Add(Time("@completed_at", job.CompletedAt));
                    parameters.Add(new SqlParameter("@progress", SqlDbType.Int) { Value = (object?)job.Progress ?? DBNull.Value });
                    parameters.Add(Text("@message", job.Message));
                    parameters.Add(Text("@error", job.Error));
                    parameters.Add(new SqlParameter("@cancellation_requested", SqlDbType.Bit) { Value = job.CancellationRequested });
                    parameters.Add(new SqlParameter("@after_us", SqlDbType.BigInt) { Value = availableAfter is { } after ? ToMicroseconds(after) : DBNull.Value });

                    object? result = await command.ExecuteScalarAsync(CancellationToken.None).AnyContext();
                    return result is string id ? id : null;
                }, canRetry: !lease.IsCallers).AnyContext();

                // A job created in a caller's transaction isn't claimable before it commits; watchers see it then.
                if (created == job.Id && !lease.IsCallers && (availableAfter is { } after ? after <= TimeSpan.Zero : job.AvailableAt <= DateTimeOffset.UtcNow))
                    SignalWork(job.Name);

                return created;
            }
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure($"create job {job.Id}", ex);
        }
    }

    /// <inheritdoc />
    async Task<JobInfo?> IJobStore.GetAsync(string jobId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        cancellationToken.ThrowIfCancellationRequested();
        if (jobId.Length > MaxIdLength)
            return null;

        try
        {
            await using var connection = await _database.OpenAsync(cancellationToken).AnyContext();
            return await ReadAsync(connection, hint => $"SELECT {Columns} FROM {_jobs}{hint} WHERE id = @id AND (expires_at IS NULL OR expires_at > SYSUTCDATETIME());",
                parameters => parameters.Add(Text("@id", jobId, MaxIdLength)),
                async reader => await reader.ReadAsync(cancellationToken).AnyContext() ? ReadJob(reader) : null, cancellationToken).AnyContext();
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure($"read job {jobId}", ex);
        }
    }

    /// <inheritdoc />
    async Task<JobPage<JobInfo>> IJobStore.QueryAsync(JobQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        DateTime? afterCreated = null;
        long afterSequence = 0;
        if (query.ContinuationToken is { } token)
        {
            int separator = token.IndexOf('|');
            if (separator != 16 || !Int64.TryParse(token.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                || !Int64.TryParse(token.AsSpan(17), NumberStyles.None, CultureInfo.InvariantCulture, out afterSequence))
                throw new ArgumentException("The continuation token is not valid.", nameof(query));

            afterCreated = new DateTime(ticks, DateTimeKind.Utc);
        }

        try
        {
            SweepIfDue();
            var sql = new StringBuilder(" WHERE (expires_at IS NULL OR expires_at > SYSUTCDATETIME())");
            if (query.State is not null)
                sql.Append(" AND state = @state");
            if (query.Name is not null)
                sql.Append(" AND name = @name");
            if (afterCreated is not null)
                sql.Append(" AND (created_at < @after_created OR (created_at = @after_created AND seq < @after_seq))");
            sql.Append(" ORDER BY created_at DESC, seq DESC;");

            string filter = sql.ToString();
            await using var connection = await _database.OpenAsync(cancellationToken).AnyContext();
            var (jobs, lastSequence) = await ReadAsync(connection, hint => $"SELECT TOP (@limit) {Columns}, seq FROM {_jobs}{hint}{filter}", parameters =>
            {
                parameters.Add(new SqlParameter("@limit", SqlDbType.Int) { Value = query.Limit + 1 });
                if (query.State is { } state)
                    parameters.Add(new SqlParameter("@state", SqlDbType.TinyInt) { Value = (byte)state });
                if (query.Name is not null)
                    parameters.Add(Text("@name", query.Name, MaxNameLength));
                if (afterCreated is { } created)
                {
                    parameters.Add(new SqlParameter("@after_created", SqlDbType.DateTime2) { Value = created });
                    parameters.Add(new SqlParameter("@after_seq", SqlDbType.BigInt) { Value = afterSequence });
                }
            }, async reader =>
            {
                var read = new List<JobInfo>(Math.Min(query.Limit + 1, 64));
                long last = 0;
                while (await reader.ReadAsync(cancellationToken).AnyContext())
                {
                    if (read.Count < query.Limit)
                        last = reader.GetInt64(24);
                    read.Add(ReadJob(reader));
                }

                return (read, last);
            }, cancellationToken).AnyContext();

            if (jobs.Count <= query.Limit)
                return new JobPage<JobInfo>(jobs, null);

            jobs.RemoveAt(jobs.Count - 1);
            return new JobPage<JobInfo>(jobs, String.Create(CultureInfo.InvariantCulture, $"{jobs[^1].CreatedAt.UtcTicks:x16}|{lastSequence}"));
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure("query jobs", ex);
        }
    }

    /// <inheritdoc />
    async Task<long> IJobStore.CountAsync(JobState? state, string? name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Listing every state when none is given lets a count by name seek IX_jobs_state_name_created once per state
        // rather than scan all of it.
        string filter = " WHERE (expires_at IS NULL OR expires_at > SYSUTCDATETIME())"
            + (state is not null ? " AND state = @state" : name is not null ? $" AND state IN ({AllStates})" : "")
            + (name is null ? "" : " AND name = @name") + ";";

        try
        {
            await using var connection = await _database.OpenAsync(cancellationToken).AnyContext();
            return await ReadAsync(connection, hint => $"SELECT COUNT_BIG(*) FROM {_jobs}{hint}{filter}", parameters =>
            {
                if (state is { } value)
                    parameters.Add(new SqlParameter("@state", SqlDbType.TinyInt) { Value = (byte)value });
                if (name is not null)
                    parameters.Add(Text("@name", name, MaxNameLength));
            }, async reader => await reader.ReadAsync(cancellationToken).AnyContext() ? reader.GetInt64(0) : 0, cancellationToken).AnyContext();
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure("count jobs", ex);
        }
    }

    /// <inheritdoc />
    async Task<IReadOnlyList<JobInfo>> IJobStore.ClaimAsync(JobClaimRequest request, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Names);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(request.LeaseDuration, TimeSpan.Zero, nameof(request));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        cancellationToken.ThrowIfCancellationRequested();

        var names = request.Names.Where(n => !String.IsNullOrEmpty(n) && n.Length <= MaxNameLength).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
            return [];

        int claimCount = Math.Min(maxCount, MaxClaimBatch);
        string requested = WriteClaimRequest(names, request.MaxPerName, claimCount);

        try
        {
            SweepIfDue();
            await using var connection = await _database.OpenAsync(cancellationToken).AnyContext();
            return await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
            {
                await using var command = SqlServerDatabase.Command(connection, _claimSql);
                command.Parameters.Add(Text("@request", requested));
                command.Parameters.Add(new SqlParameter("@max", SqlDbType.Int) { Value = claimCount });
                command.Parameters.Add(new SqlParameter("@worker_id", SqlDbType.NVarChar, -1) { Value = request.WorkerId });
                command.Parameters.Add(new SqlParameter("@lease_us", SqlDbType.BigInt) { Value = ToMicroseconds(request.LeaseDuration) });
                command.Parameters.Add(new SqlParameter("@keyed_sql", SqlDbType.NVarChar, -1) { Value = _keyedClaimSql });

                var claimed = new List<(JobInfo Job, DateTime Due, long Sequence)>(claimCount);
                await using (var reader = await command.ExecuteReaderAsync(CancellationToken.None).AnyContext())
                {
                    while (await reader.ReadAsync(CancellationToken.None).AnyContext())
                        claimed.Add((ReadJob(reader), reader.GetDateTime(24), reader.GetInt64(25)));
                }

                SetClaimsIdle(claimed.Count == 0);
                return (IReadOnlyList<JobInfo>)claimed.OrderBy(c => c.Due).ThenBy(c => c.Sequence).Select(c => c.Job).ToList();
            }, retryOnDuplicateKey: true).AnyContext();
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure("claim jobs", ex);
        }
    }

    /// <summary>
    /// With <see cref="SqlServerJobStoreOptions.WatchForNewJobs"/>, watches for due jobs of <paramref name="names"/> that
    /// any process creates, while claims find nothing: one long-running query on a connection of its own reads the end
    /// of the jobs table every few milliseconds. This store's own creates, immediate retries and releases, cancellations
    /// and deletes call back at once; other processes' retries and releases, delayed jobs coming due and expired leases
    /// are left to polls. Null, so workers only poll, when the option is off.
    /// </summary>
    Task<IAsyncDisposable?> IJobStore.SubscribeToWorkAsync(IReadOnlyCollection<string> names, Action onWorkAvailable, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(onWorkAvailable);
        cancellationToken.ThrowIfCancellationRequested();
        var watched = names.Where(n => !String.IsNullOrEmpty(n) && n.Length <= MaxNameLength).Distinct(StringComparer.Ordinal).ToList();
        if (!_watchForNewJobs || watched.Count == 0)
            return Task.FromResult<IAsyncDisposable?>(null);

        var subscription = new WorkSubscription(this, watched.ToHashSet(StringComparer.Ordinal), onWorkAvailable);
        subscription.Watcher = new RowWatcher(_database, _jobs, "name", "r.due_at <= SYSUTCDATETIME()", () => _claimsIdle ? watched : [], _ =>
        {
            // Watch again once a claim finds nothing more.
            _claimsIdle = false;
            onWorkAvailable();
        }, "jobs", _logger);
        _subscriptions.TryAdd(subscription, 0);
        subscription.Watcher.Start();
        return Task.FromResult<IAsyncDisposable?>(subscription);
    }

    private void SetClaimsIdle(bool idle)
    {
        if (_claimsIdle == idle)
            return;

        _claimsIdle = idle;
        if (idle)
        {
            foreach (var subscription in _subscriptions.Keys)
                subscription.Watcher.Changed();
        }
    }

    /// <summary>
    /// Tells this store's own subscribers at once that a job may have become claimable: one created due now (of
    /// <paramref name="name"/>), retried or released at once, or cancelled or deleted, which may free its key.
    /// </summary>
    private void SignalWork(string? name = null)
    {
        if (_subscriptions.IsEmpty)
            return;

        foreach (var subscription in _subscriptions.Keys)
        {
            if (name is null || subscription.Names.Contains(name))
                subscription.OnWorkAvailable();
        }
    }

    private sealed class WorkSubscription(SqlServerJobStore store, HashSet<string> names, Action onWorkAvailable) : IAsyncDisposable
    {
        public HashSet<string> Names { get; } = names;
        public Action OnWorkAvailable { get; } = onWorkAvailable;
        public RowWatcher Watcher { get; set; } = null!;

        public ValueTask DisposeAsync()
        {
            store._subscriptions.TryRemove(this, out _);
            return Watcher.DisposeAsync();
        }
    }

    /// <inheritdoc />
    async Task<JobLeaseStatus> IJobStore.RenewAsync(string jobId, string claimToken, TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (jobId.Length > MaxIdLength || claimToken.Length > 64)
            return JobLeaseStatus.Lost;

        try
        {
            await using var connection = await _database.OpenAsync(cancellationToken).AnyContext();
            await using var command = SqlServerDatabase.Command(connection, _renewSql);
            command.Parameters.Add(Text("@id", jobId, MaxIdLength));
            command.Parameters.Add(Text("@claim_token", claimToken, 64));
            command.Parameters.Add(new SqlParameter("@lease_us", SqlDbType.BigInt) { Value = ToMicroseconds(leaseDuration) });
            return await command.ExecuteScalarAsync(cancellationToken).AnyContext() switch
            {
                true => JobLeaseStatus.CancellationRequested,
                false => JobLeaseStatus.Renewed,
                _ => JobLeaseStatus.Lost
            };
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure($"renew job {jobId}", ex);
        }
    }

    /// <inheritdoc />
    async Task<bool> IJobStore.ReportProgressAsync(string jobId, string claimToken, int? percent, string? message, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (jobId.Length > MaxIdLength || claimToken.Length > 64)
            return false;

        try
        {
            await using var connection = await _database.OpenAsync(cancellationToken).AnyContext();
            await using var command = SqlServerDatabase.Command(connection, _progressSql);
            command.Parameters.Add(Text("@id", jobId, MaxIdLength));
            command.Parameters.Add(Text("@claim_token", claimToken, 64));
            command.Parameters.Add(new SqlParameter("@has_percent", SqlDbType.Bit) { Value = percent.HasValue });
            command.Parameters.Add(new SqlParameter("@percent", SqlDbType.Int) { Value = (object?)percent ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter("@has_message", SqlDbType.Bit) { Value = message is not null });
            command.Parameters.Add(Text("@message", message));
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).AnyContext(), CultureInfo.InvariantCulture) > 0;
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure($"report progress of job {jobId}", ex);
        }
    }

    /// <inheritdoc />
    async Task<bool> IJobStore.CompleteAsync(string jobId, string claimToken, JobCompletion completion, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        ArgumentNullException.ThrowIfNull(completion);
        cancellationToken.ThrowIfCancellationRequested();
        if (completion.State == JobState.Running)
            throw new ArgumentException("A run cannot complete as Running.", nameof(completion));
        if (jobId.Length > MaxIdLength || claimToken.Length > 64)
            return false;

        try
        {
            await _completions.SendAsync(new Completion(jobId, claimToken, completion), cancellationToken).AnyContext();
            if (completion.State == JobState.Queued && completion.RetryDelay <= TimeSpan.Zero)
                SignalWork();

            return true;
        }
        catch (FencedException)
        {
            return false;
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure($"complete job {jobId}", ex);
        }
    }

    /// <summary>
    /// Completes the runs workers finish at the same time in one transaction, so they share one commit: a completion is
    /// sent at once when none is in flight, and otherwise with the others waiting when the one in flight returns.
    /// </summary>
    private async Task<IReadOnlyList<Exception?>?> CompleteBatchAsync(IReadOnlyList<Completion> completions, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenAsync(CancellationToken.None).AnyContext();
        if (completions.Count == 1)
        {
            var (jobId, claimToken, completion) = completions[0];
            bool completed = await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
            {
                await using var command = SqlServerDatabase.Command(connection, _completeSql);
                var parameters = command.Parameters;
                parameters.Add(Text("@id", jobId, MaxIdLength));
                parameters.Add(Text("@claim_token", claimToken, 64));
                parameters.Add(new SqlParameter("@state", SqlDbType.TinyInt) { Value = (byte)completion.State });
                parameters.Add(new SqlParameter("@retry_us", SqlDbType.BigInt) { Value = ToMicroseconds(completion.RetryDelay) });
                parameters.Add(new SqlParameter("@retain_us", SqlDbType.BigInt) { Value = ToMicroseconds(completion.RetainFor) });
                parameters.Add(new SqlParameter("@refund", SqlDbType.Bit) { Value = completion.RefundAttempt });
                parameters.Add(new SqlParameter("@has_message", SqlDbType.Bit) { Value = completion.Message is not null });
                parameters.Add(Text("@message", completion.Message));
                parameters.Add(new SqlParameter("@has_error", SqlDbType.Bit) { Value = completion.Error is not null });
                parameters.Add(Text("@error", completion.Error));
                return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None).AnyContext(), CultureInfo.InvariantCulture) == 1;
            }).AnyContext();

            return completed ? null : [new FencedException()];
        }

        var done = await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
        {
            await using var command = SqlServerDatabase.Command(connection, _completeBatchSql);
            command.Parameters.Add(Text("@completions", WriteCompletions(completions)));
            command.Parameters.Add(new SqlParameter("@keyed_sql", SqlDbType.NVarChar, -1) { Value = _keyedCompleteBatchSql });
            var ids = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).AnyContext();
            do
            {
                while (await reader.ReadAsync(CancellationToken.None).AnyContext())
                    ids.Add(reader.GetString(0));
            }
            while (await reader.NextResultAsync(CancellationToken.None).AnyContext());

            return ids;
        }).AnyContext();

        return done.Count == completions.Count ? null : completions.Select(c => done.Contains(c.JobId) ? null : (Exception?)new FencedException()).ToList();
    }

    private static string WriteCompletions(IReadOnlyList<Completion> completions)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256 * completions.Count);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var (jobId, claimToken, completion) in completions)
            {
                writer.WriteStartObject();
                writer.WriteString("i", jobId);
                writer.WriteString("t", claimToken);
                writer.WriteNumber("s", (int)completion.State);
                writer.WriteNumber("r", ToMicroseconds(completion.RetryDelay));
                writer.WriteNumber("k", ToMicroseconds(completion.RetainFor));
                writer.WriteBoolean("f", completion.RefundAttempt);
                writer.WriteString("m", completion.Message);
                writer.WriteBoolean("hm", completion.Message is not null);
                writer.WriteString("e", completion.Error);
                writer.WriteBoolean("he", completion.Error is not null);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private readonly record struct Completion(string JobId, string ClaimToken, JobCompletion Run);

    /// <summary>A completion whose claim token no longer holds the job.</summary>
    private sealed class FencedException : Exception;

    /// <inheritdoc />
    async Task<bool> IJobStore.RequestCancellationAsync(string jobId, TimeSpan retainFor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        cancellationToken.ThrowIfCancellationRequested();
        if (jobId.Length > MaxIdLength)
            return false;

        try
        {
            bool cancelled = await ExecuteByIdAsync(_cancelSql, jobId, ToMicroseconds(retainFor), cancellationToken).AnyContext();
            if (cancelled)
                SignalWork();

            return cancelled;
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure($"cancel job {jobId}", ex);
        }
    }

    /// <inheritdoc />
    async Task<bool> IJobStore.DeleteAsync(string jobId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        cancellationToken.ThrowIfCancellationRequested();
        if (jobId.Length > MaxIdLength)
            return false;

        try
        {
            bool deleted = await ExecuteByIdAsync(_deleteSql, jobId, null, cancellationToken).AnyContext();
            if (deleted)
                SignalWork();

            return deleted;
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw Failure($"delete job {jobId}", ex);
        }
    }

    private async Task<bool> ExecuteByIdAsync(string sql, string jobId, long? retainMicroseconds, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenAsync(cancellationToken).AnyContext();
        return await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
        {
            await using var command = SqlServerDatabase.Command(connection, sql);
            command.Parameters.Add(Text("@id", jobId, MaxIdLength));
            if (retainMicroseconds is { } retain)
                command.Parameters.Add(new SqlParameter("@retain_us", SqlDbType.BigInt) { Value = retain });

            return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None).AnyContext(), CultureInfo.InvariantCulture) == 1;
        }).AnyContext();
    }

    /// <summary>
    /// Starts deleting finished jobs whose retention has run out, at most once a second, and returns without waiting for
    /// it. Reads already leave such jobs out, so this only keeps the table small; a failed sweep is logged, at most once
    /// a minute, and tried again next time.
    /// </summary>
    private void SweepIfDue()
    {
        lock (_sweepLock)
        {
            if (!_sweep.IsCompleted || Environment.TickCount64 < _nextSweep)
                return;

            _nextSweep = Environment.TickCount64 + SweepIntervalMilliseconds;
            _sweep = SqlServerDatabase.RunDetached(SweepAsync);
        }
    }

    private async Task SweepAsync()
    {
        try
        {
            long started = Stopwatch.GetTimestamp();
            await using var connection = await _database.OpenAsync(CancellationToken.None).AnyContext();
            for (int batch = 0; batch < MaxSweepBatches && Stopwatch.GetElapsedTime(started) < SweepTimeBudget; batch++)
            {
                await using var command = SqlServerDatabase.Command(connection, _sweepSql);
                if (await command.ExecuteNonQueryAsync().AnyContext() < SweepBatchSize)
                    return;
            }
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (now < Interlocked.Read(ref _nextSweepWarning))
                return;

            Interlocked.Exchange(ref _nextSweepWarning, now + SweepWarningIntervalMilliseconds);
            _logger.LogWarning(ex, "Could not delete the jobs whose retention ran out; finished jobs stay in the table until a sweep succeeds: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Runs a read of jobs, built by <paramref name="sql"/> around a table hint, so it never waits long for rows another
    /// transaction holds: when it waits more than <see cref="ReadLockTimeoutMilliseconds"/> for a lock, as it would for
    /// as long as a caller's transaction that created a job stays open, it is read again skipping such rows (READPAST).
    /// Without READ_COMMITTED_SNAPSHOT, the default outside Azure SQL, plain reads wait for locks; with it, they never do.
    /// A read chosen as a deadlock victim runs again. <c>read</c> reads one result set, which may be empty or cut short
    /// when the read is repeated.
    /// </summary>
    private static Task<T> ReadAsync<T>(SqlConnection connection, Func<string, string> sql, Action<SqlParameterCollection> addParameters, Func<SqlDataReader, Task<T>> read, CancellationToken cancellationToken)
    {
        string text = $"""
            SET NOCOUNT ON; SET LOCK_TIMEOUT {ReadLockTimeoutMilliseconds};
            BEGIN TRY
                {sql("")}
            END TRY
            BEGIN CATCH
                SET LOCK_TIMEOUT -1;
                IF ERROR_NUMBER() <> 1222 THROW;
                {sql(" WITH (READPAST)")}
            END CATCH
            SET LOCK_TIMEOUT -1;
            """;

        return SqlServerDatabase.RetryOnDeadlockAsync(async () =>
        {
            await using var command = SqlServerDatabase.Command(connection, text);
            addParameters(command.Parameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).AnyContext();
            var result = await read(reader).AnyContext();
            // A second result set is the read again, skipping locked rows, after the first waited too long.
            while (await reader.NextResultAsync(cancellationToken).AnyContext())
                result = await read(reader).AnyContext();

            return result;
        });
    }

    private static string WriteClaimRequest(List<string> names, IReadOnlyDictionary<string, int>? maxPerName, int claimCount)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(64 * names.Count);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (string name in names)
            {
                writer.WriteStartObject();
                writer.WriteString("n", name);
                writer.WriteNumber("m", maxPerName is not null && maxPerName.TryGetValue(name, out int max) ? Math.Clamp(max, 0, claimCount) : claimCount);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static JobInfo ReadJob(SqlDataReader reader)
    {
        return new JobInfo
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            State = (JobState)reader.GetByte(2),
            Payload = reader.IsDBNull(3) ? ReadOnlyMemory<byte>.Empty : reader.GetFieldValue<byte[]>(3),
            CorrelationId = GetString(reader, 4),
            ScheduleName = GetString(reader, 5),
            ConcurrencyKey = GetString(reader, 6),
            DeduplicationKey = GetString(reader, 7),
            Headers = HeaderJson.Read(GetString(reader, 8)),
            Attempt = reader.GetInt32(9),
            CreatedAt = ToTime(reader.GetDateTime(10)),
            AvailableAt = ToTime(reader.GetDateTime(11)),
            ScheduledFor = ToTime(reader.GetDateTime(12)),
            RetainUntil = GetTime(reader, 13),
            UpdatedAt = ToTime(reader.GetDateTime(14)),
            StartedAt = GetTime(reader, 15),
            CompletedAt = GetTime(reader, 16),
            Progress = reader.IsDBNull(17) ? null : reader.GetInt32(17),
            Message = GetString(reader, 18),
            Error = GetString(reader, 19),
            CancellationRequested = reader.GetBoolean(20),
            WorkerId = GetString(reader, 21),
            ClaimToken = GetString(reader, 22),
            LeaseExpiresAt = GetTime(reader, 23)
        };
    }

    private static string? GetString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? GetTime(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : ToTime(reader.GetDateTime(ordinal));

    private static DateTimeOffset ToTime(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    private static SqlParameter Text(string name, string? value, int size = -1) => new(name, SqlDbType.NVarChar, size) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter Time(string name, DateTimeOffset? value) => new(name, SqlDbType.DateTime2) { Value = value is { } time ? time.UtcDateTime : DBNull.Value };

    private static byte[] ToArray(ReadOnlyMemory<byte> payload)
    {
        return MemoryMarshal.TryGetArray(payload, out var segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length ? segment.Array : payload.ToArray();
    }

    /// <summary>A duration in microseconds, from zero to about 60 years, which SQL Server's DATEADD can add as seconds.</summary>
    internal static long ToMicroseconds(TimeSpan duration) => duration <= TimeSpan.Zero ? 0 : Math.Min(duration.Ticks / TimeSpan.TicksPerMicrosecond, 60L * 365 * 24 * 3600 * 1_000_000);

    /// <summary>T-SQL adding <paramref name="microseconds"/> (a bigint) to <paramref name="time"/>.</summary>
    internal static string AddMicroseconds(string time, string microseconds) =>
        $"DATEADD(microsecond, CAST({microseconds} % 1000000 AS int), DATEADD(second, CAST({microseconds} / 1000000 AS int), {time}))";

    private static void ValidateText(string value, int maxLength, string what)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, what);
        ValidateLength(value, maxLength, what);
    }

    private static void ValidateLength(string? value, int maxLength, string what)
    {
        if (value is not null && value.Length > maxLength)
            throw new ArgumentException($"The {what} is {value.Length} characters long; the SQL Server job store allows at most {maxLength}.", what);
    }

    private static JobStoreException Failure(string operation, Exception exception) => new($"Could not {operation}: {exception.Message}", exception);
}
