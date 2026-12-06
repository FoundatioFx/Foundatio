using System;
using System.Collections.Generic;
using System.Data;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Foundatio.SqlServer.Utility;

/// <summary>
/// Notices rows other processes commit to a table with an <c>IDENTITY</c> clustered key (<c>seq</c>), so idle workers
/// and receivers wake within milliseconds instead of at their next poll, without a broker or Service Broker. One
/// statement at a time runs on the server for up to <see cref="MaxWait"/>: every few milliseconds it reads the table's
/// last committed <c>seq</c> (one seek at the end of the clustered index), and when it has grown, looks only at the new
/// rows for ones that match <c>key</c> and <c>due</c>, and returns their keys.
/// </summary>
/// <remarks>
/// <para>
/// Reads skip locked rows (READPAST) and take no locks a writer waits for, so an app's open transaction is never waited
/// for, with or without READ_COMMITTED_SNAPSHOT. A row committed after a later one was already seen (identity order is
/// not commit order), a delayed row coming due, and an update that makes an old row due again are not noticed; polls
/// find those. The statement only reads, so cancelling it, when the keys change or at dispose, loses nothing.
/// </para>
/// <para>
/// It runs only while <c>getKeys</c> returns keys, so a process whose workers are all busy runs nothing; call
/// <see cref="Changed"/> when the keys may have changed.
/// </para>
/// </remarks>
internal sealed class RowWatcher : IAsyncDisposable
{
    /// <summary>How long one statement waits for a matching row before it returns and the next one starts.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);
    private const int MaxHits = 100;
    private const int MaxNewRows = 1000;
    private static readonly TimeSpan MinRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly long WarningIntervalMilliseconds = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;

    private readonly SqlServerDatabase _database;
    private readonly Func<IReadOnlyCollection<string>> _getKeys;
    private readonly Action<IReadOnlyList<string>> _onHit;
    private readonly ILogger _logger;
    private readonly string _what;
    private readonly string _sql;
    private readonly CancellationTokenSource _disposing = new();
    private readonly object _lock = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HashSet<string>? _watching;
    private CancellationTokenSource? _statement;
    private Task _loop = Task.CompletedTask;
    private SqlConnection? _connection;
    private long _nextWarning;
    private int _started;

    /// <param name="database">The database the table lives in.</param>
    /// <param name="table">The quoted table, with a <c>seq</c> identity clustered key.</param>
    /// <param name="keyColumn">The column whose values <c>getKeys</c> returns and hits report.</param>
    /// <param name="due">The condition, on alias <c>r</c>, a new row must meet to be a hit, such as being due now.</param>
    /// <param name="getKeys">The keys to watch right now; none to stop watching until <see cref="Changed"/>.</param>
    /// <param name="onHit">Called with the keys of new matching rows; must return at once.</param>
    /// <param name="what">Names what is watched, in logs.</param>
    /// <param name="logger">Logs failed statements, at most once a minute.</param>
    public RowWatcher(SqlServerDatabase database, string table, string keyColumn, string due, Func<IReadOnlyCollection<string>> getKeys,
        Action<IReadOnlyList<string>> onHit, string what, ILogger logger)
    {
        _database = database;
        _getKeys = getKeys;
        _onHit = onHit;
        _what = what;
        _logger = logger;
        // WAITFOR rounds delays under a few milliseconds down to nothing; 5 ms waits about 6. No table variables: each
        // costs a statement about half a millisecond. Tagged as a statement Foundatio runs on its own, as polls are, so
        // tracing filters can drop it.
        string matches = $"r.seq > @from AND r.seq <= @top AND r.{keyColumn} IN (SELECT value FROM OPENJSON(@keys)) AND {due}";
        _sql = $"""
            /* foundatio:background */
            SET NOCOUNT ON; SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            DECLARE @deadline datetime2(7) = DATEADD(millisecond, @wait_ms, SYSUTCDATETIME()), @top bigint, @from bigint, @hit bit = 0;
            IF @seen IS NULL SELECT @seen = ISNULL(MAX(seq), 0) FROM {table} WITH (READPAST);
            WHILE 1 = 1
            BEGIN
                SELECT @top = MAX(seq) FROM {table} WITH (READPAST);
                IF @top > @seen
                BEGIN
                    -- After a pause, while every worker was busy, only the newest rows can be new to the idle ones.
                    SET @from = CASE WHEN @top - @seen > {MaxNewRows} THEN @top - {MaxNewRows} ELSE @seen END;
                    SET @seen = @top;
                    IF EXISTS (SELECT 1 FROM {table} r WITH (READPAST) WHERE {matches})
                    BEGIN
                        SET @hit = 1;
                        BREAK;
                    END
                END
                ELSE IF @top < @seen
                    SET @seen = @top;
                IF SYSUTCDATETIME() >= @deadline BREAK;
                WAITFOR DELAY '00:00:00.005';
            END
            SELECT @seen;
            SELECT DISTINCT TOP ({MaxHits}) r.{keyColumn} FROM {table} r WITH (READPAST) WHERE @hit = 1 AND {matches};
            """;
    }

    /// <summary>Starts watching, once; the loop runs without the caller's execution context.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            _loop = SqlServerDatabase.RunDetached(RunAsync);
    }

    /// <summary>
    /// The keys may have changed: wakes the loop if it waits for keys, and restarts the statement in flight if it
    /// doesn't watch every key there is now.
    /// </summary>
    public void Changed()
    {
        CancellationTokenSource? restart = null;
        lock (_lock)
        {
            _changed.TrySetResult();
            if (_statement is not null && _watching is not null)
            {
                foreach (string key in _getKeys())
                {
                    if (!_watching.Contains(key))
                    {
                        restart = _statement;
                        break;
                    }
                }
            }
        }

        try
        {
            restart?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposing.IsCancellationRequested)
            return;

        await _disposing.CancelAsync().AnyContext();
        lock (_lock)
            _changed.TrySetResult();

        await _loop.AnyContext();
        if (_connection is { } connection)
        {
            _connection = null;
            await connection.DisposeAsync().AnyContext();
        }

        _disposing.Dispose();
    }

    private async Task RunAsync()
    {
        var token = _disposing.Token;
        long? seen = null;
        var retryDelay = MinRetryDelay;
        while (!token.IsCancellationRequested)
        {
            Task changed;
            HashSet<string> keys;
            CancellationTokenSource statement;
            lock (_lock)
            {
                changed = _changed.Task;
                keys = new HashSet<string>(_getKeys(), StringComparer.Ordinal);
                if (keys.Count > 0)
                {
                    if (changed.IsCompleted)
                        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                    _watching = keys;
                    _statement = statement = CancellationTokenSource.CreateLinkedTokenSource(token);
                }
                else
                {
                    if (changed.IsCompleted)
                    {
                        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        continue;
                    }

                    statement = null!;
                }
            }

            if (keys.Count == 0)
            {
                await changed.AnyContext();
                continue;
            }

            try
            {
                var (top, hits) = await WatchAsync(keys, seen, statement.Token).AnyContext();
                seen = top;
                retryDelay = MinRetryDelay;
                if (hits.Count > 0)
                    _onHit(hits);
            }
            catch (OperationCanceledException) when (statement.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (!token.IsCancellationRequested && !statement.IsCancellationRequested)
            {
                LogFailure(ex, retryDelay);
                try
                {
                    await Task.Delay(retryDelay, token).AnyContext();
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
            }
            catch (Exception) when (token.IsCancellationRequested || statement.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_lock)
                {
                    _statement = null;
                    _watching = null;
                }

                statement.Dispose();
            }
        }
    }

    private async Task<(long Seen, IReadOnlyList<string> Hits)> WatchAsync(HashSet<string> keys, long? seen, CancellationToken cancellationToken)
    {
        // A connection of the watcher's own, outside the pool, kept for the next statement unless this one fails or is
        // cancelled.
        var connection = _connection ??= await _database.OpenUnpooledAsync(cancellationToken).AnyContext();
        try
        {
            return await WatchAsync(connection, keys, seen, cancellationToken).AnyContext();
        }
        catch
        {
            _connection = null;
            await connection.DisposeAsync().AnyContext();
            throw;
        }
    }

    private async Task<(long Seen, IReadOnlyList<string> Hits)> WatchAsync(SqlConnection connection, HashSet<string> keys, long? seen, CancellationToken cancellationToken)
    {
        await using var command = SqlServerDatabase.Command(connection, _sql);
        command.CommandTimeout = (int)MaxWait.TotalSeconds + 30;
        command.Parameters.Add(new SqlParameter("@keys", SqlDbType.NVarChar, -1) { Value = WriteKeys(keys) });
        command.Parameters.Add(new SqlParameter("@seen", SqlDbType.BigInt) { Value = (object?)seen ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@wait_ms", SqlDbType.Int) { Value = (int)MaxWait.TotalMilliseconds });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).AnyContext();
        long top = await reader.ReadAsync(cancellationToken).AnyContext() ? reader.GetInt64(0) : seen ?? 0;
        var hits = new List<string>();
        if (await reader.NextResultAsync(cancellationToken).AnyContext())
        {
            while (await reader.ReadAsync(cancellationToken).AnyContext())
                hits.Add(reader.GetString(0));
        }

        return (top, hits);
    }

    private void LogFailure(Exception exception, TimeSpan retryDelay)
    {
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref _nextWarning))
        {
            _logger.LogDebug(exception, "Could not watch for new {What}; trying again in {RetryDelay}", _what, retryDelay);
            return;
        }

        Interlocked.Exchange(ref _nextWarning, now + WarningIntervalMilliseconds);
        _logger.LogWarning(exception, "Could not watch for new {What}, so idle workers find them at their next poll; trying again in {RetryDelay}: {Message}", _what, retryDelay, exception.Message);
    }

    private static string WriteKeys(IEnumerable<string> keys)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (string key in keys)
                writer.WriteStringValue(key);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
