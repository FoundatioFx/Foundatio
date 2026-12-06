using System;
using System.Globalization;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Foundatio.EntityFrameworkCore;

/// <summary>The databases the outbox can claim from, each with row locks that skip rows other claims hold.</summary>
internal enum OutboxDialect
{
    SqlServer,
    PostgreSql,
    Sqlite
}

/// <summary>
/// The outbox's statements for one context's model, with the table and column names it maps (a naming convention may
/// change them). Times that decide what is due are the database's, so every process judges them on one clock.
/// </summary>
internal sealed class OutboxSql
{
    public const string SqlServerProvider = "Microsoft.EntityFrameworkCore.SqlServer";
    public const string PostgreSqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
    public const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>Starts the claim, which every dispatcher runs on a timer, so tracing filters can tell it apart.</summary>
    private const string Background = FoundatioDiagnostics.BackgroundCommandTag + "\n";

    /// <summary>The columns every claim returns, in this order.</summary>
    public static readonly string[] ClaimedProperties =
    [
        nameof(OutboxMessage.Id), nameof(OutboxMessage.Destination), nameof(OutboxMessage.MessageType), nameof(OutboxMessage.Body),
        nameof(OutboxMessage.Headers), nameof(OutboxMessage.DeliverAt), nameof(OutboxMessage.ExpiresAt), nameof(OutboxMessage.GroupKey),
        nameof(OutboxMessage.DeduplicationId), nameof(OutboxMessage.CreatedAt), nameof(OutboxMessage.Attempts)
    ];

    private OutboxSql(OutboxDialect dialect, string table, Func<string, string> column)
    {
        Dialect = dialect;
        string id = column(nameof(OutboxMessage.Id));
        string availableAt = column(nameof(OutboxMessage.AvailableAt));
        string parkedAt = column(nameof(OutboxMessage.ParkedAt));
        string attempts = column(nameof(OutboxMessage.Attempts));
        string createdAt = column(nameof(OutboxMessage.CreatedAt));
        string lastError = column(nameof(OutboxMessage.LastError));
        string due = $"{parkedAt} IS NULL AND ({availableAt} IS NULL OR {availableAt} <= {Now})";
        string claimed = String.Join(", ", ClaimedProperties.Select(column));

        Claim = Background + dialect switch
        {
            // Ordering by ParkedAt, which is null for every due row, too lets the claim read the (ParkedAt, CreatedAt) index
            // in order and stop after @max rows; PostgreSQL sorts every due row without it.
            // UPDLOCK, READPAST: concurrent claims skip each other's rows, and rows an uncommitted transaction inserted,
            // instead of waiting. The hints take locks under READ_COMMITTED_SNAPSHOT too. READPAST needs READ COMMITTED,
            // which a pooled connection may not be in: the pool keeps the isolation level a TransactionScope (Serializable
            // by default) left on it.
            OutboxDialect.SqlServer => $"""
                SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
                WITH due AS (SELECT TOP (@max) * FROM {table} WITH (ROWLOCK, UPDLOCK, READPAST) WHERE {due} ORDER BY {parkedAt}, {createdAt})
                UPDATE due SET {availableAt} = {After("@lease")}, {attempts} = {attempts} + 1
                OUTPUT {String.Join(", ", ClaimedProperties.Select(p => "inserted." + column(p)))};
                """,
            OutboxDialect.PostgreSql => $"""
                UPDATE {table} SET {availableAt} = {After("@lease")}, {attempts} = {attempts} + 1
                WHERE {id} IN (SELECT {id} FROM {table} WHERE {due} ORDER BY {parkedAt}, {createdAt} LIMIT @max FOR UPDATE SKIP LOCKED)
                RETURNING {claimed};
                """,
            // SQLite has one writer at a time, so the statement claims atomically without row locks.
            _ => $"""
                UPDATE {table} SET {availableAt} = {After("@lease")}, {attempts} = {attempts} + 1
                WHERE {id} IN (SELECT {id} FROM {table} WHERE {due} ORDER BY {parkedAt}, {createdAt} LIMIT @max)
                RETURNING {claimed};
                """
        };

        CompletePrefix = $"DELETE FROM {table} WHERE {id} IN (";
        Retry = $"UPDATE {table} SET {availableAt} = {After("@delay")}, {lastError} = @error WHERE {id} = @id AND {parkedAt} IS NULL;";
        Park = $"UPDATE {table} SET {parkedAt} = {Now}, {availableAt} = NULL, {lastError} = @error WHERE {id} = @id;";
        string pending = $"COUNT(CASE WHEN {parkedAt} IS NULL THEN 1 END)", parked = $"COUNT({parkedAt})", oldest = $"MIN(CASE WHEN {parkedAt} IS NULL THEN {createdAt} END)";
        Stats = dialect == OutboxDialect.SqlServer
            // Without READ_COMMITTED_SNAPSHOT, a plain count waits for the rows an app's open transaction inserted for as
            // long as it stays open; after waiting half a second, count again skipping locked rows, which are either
            // uncommitted or being claimed. READPAST needs READ COMMITTED, as in the claim.
            ? $"""
                SET NOCOUNT ON;
                SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
                DECLARE @pending bigint, @parked bigint, @oldest datetime2(7);
                SET LOCK_TIMEOUT 500;
                BEGIN TRY
                    SELECT @pending = {pending}, @parked = {parked}, @oldest = {oldest} FROM {table};
                END TRY
                BEGIN CATCH
                    SET LOCK_TIMEOUT -1;
                    IF ERROR_NUMBER() <> 1222 THROW;
                    SELECT @pending = {pending}, @parked = {parked}, @oldest = {oldest} FROM {table} WITH (READPAST);
                END CATCH
                SET LOCK_TIMEOUT -1;
                SELECT @pending, @parked, @oldest;
                """
            : $"SELECT {pending}, {parked}, {oldest} FROM {table};";
    }

    public OutboxDialect Dialect { get; }

    /// <summary>Claims up to <c>@max</c> due messages for <c>@lease</c> and returns <see cref="ClaimedProperties"/>.</summary>
    public string Claim { get; }

    /// <summary>Followed by the ids' parameters and <c>)</c>.</summary>
    public string CompletePrefix { get; }

    /// <summary>Makes <c>@id</c> due after <c>@delay</c> and records <c>@error</c>.</summary>
    public string Retry { get; }

    /// <summary>Parks <c>@id</c> and records <c>@error</c>.</summary>
    public string Park { get; }

    /// <summary>Pending count, parked count, oldest pending creation time.</summary>
    public string Stats { get; }

    private string Now => Dialect switch
    {
        OutboxDialect.SqlServer => "SYSUTCDATETIME()",
        // clock_timestamp(), not now(): now() is when the transaction began.
        OutboxDialect.PostgreSql => "clock_timestamp()",
        // The text format EF Core's SQLite provider stores DateTime in, so values compare as text.
        _ => "strftime('%Y-%m-%d %H:%M:%f', 'now')"
    };

    /// <summary>The database's time after the duration in parameter <paramref name="parameter"/> (see <see cref="FormatDuration"/>).</summary>
    private string After(string parameter) => Dialect switch
    {
        OutboxDialect.SqlServer => $"DATEADD(millisecond, {parameter}, SYSUTCDATETIME())",
        OutboxDialect.PostgreSql => $"clock_timestamp() + {parameter} * interval '1 millisecond'",
        _ => $"strftime('%Y-%m-%d %H:%M:%f', 'now', {parameter})"
    };

    /// <summary>A duration as the parameter of <see cref="After"/> takes it: milliseconds, or an SQLite date modifier.</summary>
    public object FormatDuration(TimeSpan duration)
    {
        long milliseconds = (long)Math.Ceiling(Math.Max(0, duration.TotalMilliseconds));
        return Dialect == OutboxDialect.Sqlite
            ? String.Create(CultureInfo.InvariantCulture, $"+{milliseconds / 1000d:0.###} seconds")
            : (object)(int)Math.Min(milliseconds, Int32.MaxValue);
    }

    /// <summary>The dialect of <paramref name="providerName"/>, or null for a database the outbox can't claim from safely.</summary>
    public static OutboxDialect? GetDialect(string? providerName) => providerName switch
    {
        SqlServerProvider => OutboxDialect.SqlServer,
        PostgreSqlProvider => OutboxDialect.PostgreSql,
        SqliteProvider => OutboxDialect.Sqlite,
        _ => null
    };

    /// <summary>The statements for <paramref name="db"/>'s model and provider.</summary>
    /// <exception cref="InvalidOperationException">The provider is not supported or the model doesn't map the outbox.</exception>
    public static OutboxSql Create(DbContext db)
    {
        string? provider = db.Database.ProviderName;
        var dialect = GetDialect(provider) ?? throw new InvalidOperationException(
            $"The outbox supports SQL Server, PostgreSQL (Npgsql) and SQLite, but {db.GetType().Name} uses {provider ?? "no provider"}. Other databases can't skip rows another dispatcher has claimed.");

        var entity = db.Model.FindEntityType(typeof(OutboxMessage)) ?? throw new InvalidOperationException(
            $"{db.GetType().Name} doesn't map the outbox table. Call modelBuilder.AddFoundatioOutbox() in its OnModelCreating, then add a migration.");

        string tableName = entity.GetTableName() ?? throw new InvalidOperationException("The outbox entity must be mapped to a table.");
        string? schema = entity.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(tableName, schema);
        var sql = db.GetService<ISqlGenerationHelper>();
        return new OutboxSql(dialect, sql.DelimitIdentifier(tableName, schema),
            property => sql.DelimitIdentifier(entity.FindProperty(property)!.GetColumnName(storeObject)!));
    }
}
