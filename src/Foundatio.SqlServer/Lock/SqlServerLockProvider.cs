using System;
using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Foundatio.SqlServer.Utility;
using Foundatio.Utility;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Lock;

/// <summary>
/// A distributed lock provider on SQL Server: each held lock is a row of the <c>locks</c> table, keyed by resource,
/// expiring on the database's clock, so apps whose durable state lives in SQL Server need no cache for locking.
/// </summary>
/// <remarks>
/// A waiting acquire polls the table, backing off from 50 milliseconds to a second and never past the holder's
/// expiry; a lock released through this provider wakes its waiters in the same process at once. Resources are compared
/// case-sensitively, by code point, and are at most 450 characters. The table is created on first use unless
/// <see cref="SqlServerLockProviderOptions.CreateSchema"/> is false; <see cref="GetSchemaScript"/> returns its DDL.
/// </remarks>
public sealed class SqlServerLockProvider : ILockProvider, IHaveLogger, IHaveLoggerFactory, IHaveTimeProvider
{
    private const int MaxResourceLength = 450;
    private static readonly TimeSpan DefaultTimeUntilExpires = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MinPollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxPollInterval = TimeSpan.FromSeconds(1);

    private readonly SqlServerDatabase _database;
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ReleaseSignal> _waiters = new(StringComparer.Ordinal);
    private readonly string _acquireSql;
    private readonly string _isLockedSql;
    private readonly string _releaseSql;
    private readonly string _forceReleaseSql;
    private readonly string _renewSql;

    /// <summary>Creates a lock provider on the database <paramref name="connectionString"/> names.</summary>
    /// <exception cref="ArgumentException">The connection string or <see cref="SqlServerLockProviderOptions.Schema"/> is not valid.</exception>
    public SqlServerLockProvider(string connectionString, SqlServerLockProviderOptions? options = null)
    {
        options ??= new SqlServerLockProviderOptions();
        SqlServerDatabase.ValidateSchema(options.Schema);
        _loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<SqlServerLockProvider>();
        _database = new SqlServerDatabase(connectionString, options.Schema, "lock provider", options.CreateSchema ? GetSchemaScript(options) : null, _logger);
        _timeProvider = options.TimeProvider ?? TimeProvider.System;

        string locks = _database.Table("locks");
        string expiresAt = $"CASE WHEN @ttl_us IS NULL THEN NULL ELSE {Jobs.Store.SqlServerJobStore.AddMicroseconds("@now", "@ttl_us")} END";
        _acquireSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME(), @acquired int;
            BEGIN TRAN;
            UPDATE {locks} WITH (UPDLOCK, HOLDLOCK) SET lock_id = @lock_id, acquired_at = @now, expires_at = {expiresAt}
            WHERE resource = @resource AND expires_at <= @now;
            SET @acquired = @@ROWCOUNT;
            IF @acquired = 0
            BEGIN
                INSERT INTO {locks} (resource, lock_id, acquired_at, expires_at)
                SELECT @resource, @lock_id, @now, {expiresAt}
                WHERE NOT EXISTS (SELECT 1 FROM {locks} WITH (UPDLOCK, HOLDLOCK) WHERE resource = @resource);
                SET @acquired = @@ROWCOUNT;
            END
            COMMIT;
            IF @acquired > 0
                SELECT CAST(-1 AS bigint);
            ELSE
                SELECT CASE WHEN expires_at IS NULL OR expires_at <= @now THEN CAST(0 AS bigint) ELSE DATEDIFF_BIG(millisecond, @now, expires_at) END FROM {locks} WHERE resource = @resource;
            """;
        _isLockedSql = $"SELECT CASE WHEN EXISTS (SELECT 1 FROM {locks} WHERE resource = @resource AND (expires_at IS NULL OR expires_at > SYSUTCDATETIME())) THEN 1 ELSE 0 END;";
        _releaseSql = $"DELETE FROM {locks} WHERE resource = @resource AND lock_id = @lock_id;";
        _forceReleaseSql = $"DELETE FROM {locks} WHERE resource = @resource;";
        _renewSql = $"""
            SET NOCOUNT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            UPDATE {locks} SET expires_at = {expiresAt} WHERE resource = @resource AND lock_id = @lock_id;
            """;
    }

    ILogger IHaveLogger.Logger => _logger;
    ILoggerFactory IHaveLoggerFactory.LoggerFactory => _loggerFactory;
    TimeProvider IHaveTimeProvider.TimeProvider => _timeProvider;

    /// <summary>
    /// Returns the idempotent T-SQL that creates the provider's schema and <c>locks</c> table when they don't exist, for an
    /// app's migrations. It is one batch, without <c>GO</c>.
    /// </summary>
    /// <param name="options">The options the provider will use; only <see cref="SqlServerLockProviderOptions.Schema"/> matters.</param>
    public static string GetSchemaScript(SqlServerLockProviderOptions? options = null)
    {
        string schema = (options ?? new SqlServerLockProviderOptions()).Schema;
        SqlServerDatabase.ValidateSchema(schema);
        return SqlServerDatabase.CreateSchemaStatement(schema) + $"""
            IF OBJECT_ID(N'{schema}.locks', N'U') IS NULL
                CREATE TABLE {SqlServerDatabase.Quote(schema)}.[locks] (
                    resource nvarchar({MaxResourceLength}) {SqlServerDatabase.Ordinal} NOT NULL,
                    lock_id nvarchar(64) {SqlServerDatabase.Ordinal} NOT NULL,
                    acquired_at datetime2(7) NOT NULL,
                    expires_at datetime2(7) NULL,
                    CONSTRAINT [PK_locks] PRIMARY KEY CLUSTERED (resource)
                );
            """;
    }

    /// <inheritdoc />
    public async Task<ILock> AcquireAsync(string resource, TimeSpan? timeUntilExpires = null, bool releaseOnDispose = true, CancellationToken cancellationToken = default)
    {
        return await TryAcquireAsync(resource, timeUntilExpires, releaseOnDispose, cancellationToken).AnyContext()
            ?? throw new LockAcquisitionTimeoutException(resource);
    }

    /// <summary>
    /// Acquires the lock on <paramref name="resource"/>, waiting until it is free or <paramref name="cancellationToken"/>
    /// is cancelled; always tries once, even with a cancelled token.
    /// </summary>
    /// <param name="resource">The resource to lock.</param>
    /// <param name="timeUntilExpires">How long the lock lasts unless renewed: 20 minutes when null, and until released when <see cref="TimeSpan.Zero"/>.</param>
    /// <param name="releaseOnDispose">Whether disposing the lock releases it.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The lock, or null when it could not be acquired before the token was cancelled.</returns>
    public async Task<ILock?> TryAcquireAsync(string resource, TimeSpan? timeUntilExpires = null, bool releaseOnDispose = true, CancellationToken cancellationToken = default)
    {
        ValidateResource(resource);
        var duration = timeUntilExpires ?? DefaultTimeUntilExpires;
        string lockId = Guid.NewGuid().ToString("N");
        var started = Stopwatch.GetTimestamp();
        var interval = MinPollInterval;

        ReleaseSignal? signal = null;
        try
        {
            while (true)
            {
                var signalled = signal?.Next();
                long remainingMilliseconds = await TryAcquireOnceAsync(resource, lockId, duration).AnyContext();
                if (remainingMilliseconds < 0)
                {
                    var waited = Stopwatch.GetElapsedTime(started);
                    _logger.LogDebug("Acquired lock {Resource} ({LockId}) after {Duration:g}", resource, lockId, waited);
                    return new SqlServerLock(this, resource, lockId, _timeProvider.GetUtcNow().UtcDateTime, waited, releaseOnDispose);
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug("Could not acquire lock {Resource} before cancellation, after {Duration:g}", resource, Stopwatch.GetElapsedTime(started));
                    return null;
                }

                if (signal is null)
                {
                    signal = _waiters.AddOrUpdate(resource, _ => new ReleaseSignal(), (_, existing) => existing.AddWaiter());
                    continue;
                }

                var wait = interval;
                if (remainingMilliseconds > 0 && TimeSpan.FromMilliseconds(remainingMilliseconds) < wait)
                    wait = TimeSpan.FromMilliseconds(Math.Max(remainingMilliseconds, 1));

                try
                {
                    await signalled!.WaitAsync(wait, cancellationToken).AnyContext();
                    interval = MinPollInterval;
                }
                catch (TimeoutException)
                {
                    interval = TimeSpan.FromTicks(Math.Min(interval.Ticks * 2, MaxPollInterval.Ticks));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            }
        }
        finally
        {
            if (signal is not null && signal.RemoveWaiter())
                _waiters.TryRemove(new(resource, signal));
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsLockedAsync(string resource)
    {
        ValidateResource(resource);
        return Convert.ToInt32(await ExecuteAsync(_isLockedSql, resource, null, null, scalar: true).AnyContext(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(string resource, string lockId)
    {
        ValidateResource(resource);
        ArgumentException.ThrowIfNullOrEmpty(lockId);
        await ExecuteAsync(_releaseSql, resource, lockId, null, scalar: false).AnyContext();
        Signal(resource);
        _logger.LogDebug("Released lock {Resource} ({LockId})", resource, lockId);
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(string resource)
    {
        ValidateResource(resource);
        await ExecuteAsync(_forceReleaseSql, resource, null, null, scalar: false).AnyContext();
        Signal(resource);
        _logger.LogDebug("Released lock {Resource}", resource);
    }

    /// <inheritdoc />
    public async Task RenewAsync(string resource, string lockId, TimeSpan? timeUntilExpires = null)
    {
        ValidateResource(resource);
        ArgumentException.ThrowIfNullOrEmpty(lockId);
        await ExecuteAsync(_renewSql, resource, lockId, timeUntilExpires ?? DefaultTimeUntilExpires, scalar: false).AnyContext();
    }

    /// <summary>One attempt: -1 when acquired, otherwise how many milliseconds the holder's lock has left (0 when it never expires).</summary>
    private async Task<long> TryAcquireOnceAsync(string resource, string lockId, TimeSpan duration)
    {
        try
        {
            return await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
                Convert.ToInt64(await ExecuteAsync(_acquireSql, resource, lockId, duration, scalar: true).AnyContext() ?? 0L, System.Globalization.CultureInfo.InvariantCulture)).AnyContext();
        }
        catch (LockException ex)
        {
            _logger.LogWarning(ex, "Error acquiring lock {Resource} ({LockId})", resource, lockId);
            return 0;
        }
    }

    private async Task<object?> ExecuteAsync(string sql, string resource, string? lockId, TimeSpan? timeUntilExpires, bool scalar)
    {
        try
        {
            await using var connection = await _database.OpenAsync(CancellationToken.None).AnyContext();
            await using var command = SqlServerDatabase.Command(connection, sql);
            command.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, MaxResourceLength) { Value = resource });
            if (lockId is not null)
                command.Parameters.Add(new SqlParameter("@lock_id", SqlDbType.NVarChar, 64) { Value = lockId });
            if (timeUntilExpires is { } ttl)
                command.Parameters.Add(new SqlParameter("@ttl_us", SqlDbType.BigInt) { Value = ttl == TimeSpan.Zero ? DBNull.Value : Math.Max(1, Jobs.Store.SqlServerJobStore.ToMicroseconds(ttl)) });

            if (scalar)
                return await command.ExecuteScalarAsync().AnyContext() is { } value and not DBNull ? value : null;

            await command.ExecuteNonQueryAsync().AnyContext();
            return null;
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex) && ex is not SqlException { Number: 1205 or 1222 })
        {
            throw new LockException($"Could not reach the lock table for {resource}: {ex.Message}", ex);
        }
    }

    private void Signal(string resource)
    {
        if (_waiters.TryGetValue(resource, out var signal))
            signal.Set();
    }

    private static void ValidateResource(string resource)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        if (resource.Length > MaxResourceLength)
            throw new ArgumentException($"The lock resource is {resource.Length} characters long; the SQL Server lock provider allows at most {MaxResourceLength}.", nameof(resource));
    }

    /// <summary>Wakes this process's waiters for one resource when it is released here; counts them so the last one removes it.</summary>
    private sealed class ReleaseSignal
    {
        private readonly object _lock = new();
        private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiters = 1;

        public ReleaseSignal AddWaiter()
        {
            Interlocked.Increment(ref _waiters);
            return this;
        }

        /// <returns>True when this was the last waiter.</returns>
        public bool RemoveWaiter() => Interlocked.Decrement(ref _waiters) == 0;

        /// <summary>The task the next release completes. Take it before trying, so a release during the try is not missed.</summary>
        public Task Next()
        {
            lock (_lock)
                return _released.Task;
        }

        public void Set()
        {
            TaskCompletionSource released;
            lock (_lock)
            {
                released = _released;
                _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            released.TrySetResult();
        }
    }
}
