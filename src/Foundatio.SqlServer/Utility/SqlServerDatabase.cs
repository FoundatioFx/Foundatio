using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.SqlServer.Utility;

/// <summary>
/// The connection, schema and DDL a store, lock provider or transport shares: it opens connections, creates its tables
/// once (under an application lock, so processes starting together don't race), and retries a statement chosen as a
/// deadlock victim. A failed schema creation is tried again on a later call, waiting from a second up to 30 seconds
/// between tries, and calls meanwhile fail with its error.
/// </summary>
internal sealed class SqlServerDatabase
{
    /// <summary>The collation of every identifier column: names and ids compare by code point, case-sensitively, as in Foundatio.</summary>
    public const string Ordinal = "COLLATE Latin1_General_100_BIN2";

    /// <summary>Starts a statement that runs on a timer, such as a poll, so tracing filters and Query Store can tell it apart.</summary>
    public const string Background = FoundatioDiagnostics.BackgroundCommandTag + "\n";

    private const int MaxDeadlockRetries = 5;
    private const long MinSchemaRetryMilliseconds = 1000;
    private const long MaxSchemaRetryMilliseconds = 30_000;
    private readonly string _connectionString;
    private string? _unpooledConnectionString;
    private readonly string _component;
    private readonly string? _schemaScript;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private Task? _ready;
    private long _schemaRetryAt;
    private long _schemaRetryMilliseconds = MinSchemaRetryMilliseconds;

    /// <param name="connectionString">The connection string.</param>
    /// <param name="schema">The database schema the tables live in.</param>
    /// <param name="component">Names the component in errors, for example "job store".</param>
    /// <param name="schemaScript">The idempotent DDL to run before first use, or null when the app creates the tables itself.</param>
    /// <param name="logger">Logs failed schema creations.</param>
    public SqlServerDatabase(string connectionString, string schema, string component, string? schemaScript, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ValidateSchema(schema);
        try
        {
            // The component's own connections never join an ambient System.Transactions transaction: only writes through a
            // SqlServerTransactionScope take part in the caller's transaction.
            ConnectionString = new SqlConnectionStringBuilder(connectionString) { Enlist = false };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            throw new ArgumentException($"The SQL Server connection string is not valid: {ex.Message}", nameof(connectionString), ex);
        }

        _connectionString = ConnectionString.ConnectionString;
        _component = component;
        _schemaScript = schemaScript;
        _logger = logger ?? NullLogger.Instance;
        Schema = schema;
    }

    public SqlConnectionStringBuilder ConnectionString { get; }

    public string Schema { get; }

    /// <summary>A table name in the schema, quoted.</summary>
    public string Table(string name) => $"{Quote(Schema)}.{Quote(name)}";

    /// <summary>Opens a connection, creating the tables first when this is the first call.</summary>
    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).AnyContext();
        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).AnyContext();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().AnyContext();
            throw;
        }
    }

    /// <summary>
    /// Opens a connection outside the pool, creating the tables first when this is the first call, for a caller that
    /// keeps it open and cancels statements on it: a cancelled statement then can't leave a pooled connection that
    /// another caller gets in a bad state.
    /// </summary>
    public async Task<SqlConnection> OpenUnpooledAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).AnyContext();
        var connection = new SqlConnection(_unpooledConnectionString ??= new SqlConnectionStringBuilder(_connectionString) { Pooling = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).AnyContext();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().AnyContext();
            throw;
        }
    }

    /// <summary>
    /// The connection and transaction a write runs in: the open <see cref="SqlServerTransactionScope"/>'s, or a new
    /// connection of the component's own. Dispose the lease to close the component's connection.
    /// </summary>
    public async Task<ConnectionLease> OpenForWriteAsync(CancellationToken cancellationToken)
    {
        var scope = SqlServerTransactionScope.For(ConnectionString, _component);
        if (scope is not null)
        {
            await EnsureSchemaAsync(cancellationToken).AnyContext();
            return new ConnectionLease(scope.Connection, scope.Transaction, owned: false);
        }

        return new ConnectionLease(await OpenAsync(cancellationToken).AnyContext(), null, owned: true);
    }

    /// <summary>Creates a command on <paramref name="connection"/> for <paramref name="text"/>.</summary>
    public static SqlCommand Command(SqlConnection connection, string text, SqlTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = text;
        command.Transaction = transaction;
        return command;
    }

    /// <summary>
    /// Runs <paramref name="operation"/> again, up to a few times, when SQL Server chose it as a deadlock victim (which
    /// rolled it back), or, with <paramref name="retryOnDuplicateKey"/>, when it lost a race to insert a key.
    /// </summary>
    public static async Task<T> RetryOnDeadlockAsync<T>(Func<Task<T>> operation, bool canRetry = true, bool retryOnDuplicateKey = false)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await operation().AnyContext();
            }
            catch (SqlException ex) when (canRetry && (IsDeadlock(ex) || (retryOnDuplicateKey && ex.Number is 2601 or 2627)) && attempt < MaxDeadlockRetries)
            {
                await Task.Delay(Random.Shared.Next(1, 10 * attempt)).AnyContext();
            }
        }
    }

    /// <summary>True for deadlock victims and failed lock requests (1205, 1222), which rolled the statement back.</summary>
    public static bool IsDeadlock(SqlException exception) => exception.Number is 1205 or 1222;

    /// <summary>True for the exceptions SqlClient throws for database and connection failures.</summary>
    public static bool IsFailure(Exception exception) => exception is DbException or TimeoutException
        || (exception is InvalidOperationException && exception.Source?.Contains("SqlClient", StringComparison.Ordinal) == true);

    private Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaScript is null)
            return Task.CompletedTask;

        lock (_lock)
        {
            if (_ready is null || ((_ready.IsFaulted || _ready.IsCanceled) && Environment.TickCount64 >= _schemaRetryAt))
                _ready = RunDetached(CreateSchemaAsync);

            return _ready.IsCompletedSuccessfully ? Task.CompletedTask : _ready.WaitAsync(cancellationToken);
        }
    }

    private async Task CreateSchemaAsync()
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync().AnyContext();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync().AnyContext();
            await using (var lockCommand = Command(connection, """
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
                IF @result < 0 THROW 50000, N'Timed out waiting for another process to create the schema.', 1;
                """, transaction))
            {
                lockCommand.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = $"foundatio:schema:{Schema}" });
                await lockCommand.ExecuteNonQueryAsync().AnyContext();
            }

            await using (var command = Command(connection, _schemaScript!, transaction))
            {
                command.CommandTimeout = 120;
                await command.ExecuteNonQueryAsync().AnyContext();
            }

            await transaction.CommitAsync().AnyContext();
            lock (_lock)
                _schemaRetryMilliseconds = MinSchemaRetryMilliseconds;
        }
        catch (Exception ex)
        {
            long retryIn;
            lock (_lock)
            {
                retryIn = _schemaRetryMilliseconds;
                _schemaRetryAt = Environment.TickCount64 + retryIn;
                _schemaRetryMilliseconds = Math.Min(retryIn * 2, MaxSchemaRetryMilliseconds);
            }

            _logger.LogWarning(ex, "Could not create the {Component}'s tables in schema {Schema}; trying again in {RetryIn} ms: {Message}", _component, Schema, retryIn, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Starts <paramref name="work"/> on the thread pool without the caller's execution context, so a loop or the schema
    /// creation started from inside an app's <c>TransactionScope</c>, <see cref="SqlServerTransactionScope"/> or
    /// activity doesn't inherit it.
    /// </summary>
    public static Task RunDetached(Func<Task> work)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return Task.Run(work);

        using (ExecutionContext.SuppressFlow())
            return Task.Run(work);
    }

    /// <summary>Quotes an identifier with brackets.</summary>
    public static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    /// <summary>A schema name is 1 to 128 letters, digits and underscores, starting with a letter or underscore.</summary>
    public static void ValidateSchema(string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        bool valid = schema.Length <= 128 && (Char.IsAsciiLetter(schema[0]) || schema[0] == '_');
        foreach (char c in schema)
            valid &= Char.IsAsciiLetterOrDigit(c) || c == '_';

        if (!valid)
            throw new ArgumentException($"\"{schema}\" is not a valid schema name. Use up to 128 letters, digits and underscores, starting with a letter or underscore.", nameof(schema));
    }

    /// <summary>
    /// The start of an idempotent schema script: the SET options filtered indexes need, which tools such as
    /// <c>sqlcmd</c> leave off by default, and the statement that creates <paramref name="schema"/> when it does not exist.
    /// CREATE SCHEMA must be alone in its batch, so it runs through EXEC.
    /// </summary>
    public static string CreateSchemaStatement(string schema) =>
        $"SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;\nIF SCHEMA_ID(N'{schema}') IS NULL EXEC(N'CREATE SCHEMA {Quote(schema)}');\n";

    /// <summary>
    /// <paramref name="createIndex"/>, run only when <paramref name="table"/> has no index named <paramref name="index"/>,
    /// so a script that stopped part way adds the indexes it missed when it runs again.
    /// </summary>
    public static string CreateIndexStatement(string schema, string table, string index, string createIndex) =>
        $"IF INDEXPROPERTY(OBJECT_ID(N'{schema}.{table}'), N'{index}', 'IndexID') IS NULL {createIndex};";

    /// <summary>A connection and transaction a write runs in; disposing closes the connection only when it is the component's own.</summary>
    public readonly struct ConnectionLease(SqlConnection connection, SqlTransaction? transaction, bool owned) : IAsyncDisposable
    {
        public SqlConnection Connection { get; } = connection;
        public SqlTransaction? Transaction { get; } = transaction;

        /// <summary>True when the write joins the caller's transaction, which must not be committed or rolled back here.</summary>
        public bool IsCallers => !owned;

        public ValueTask DisposeAsync() => owned ? Connection.DisposeAsync() : ValueTask.CompletedTask;
    }
}
