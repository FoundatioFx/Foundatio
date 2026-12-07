using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Foundatio.Messaging;
using Microsoft.Data.SqlClient;

namespace Foundatio.SqlServer;

/// <summary>
/// The <see cref="TransactionalScope"/> of your own SQL Server transaction: the messages Foundatio sends and publishes
/// (<c>SqlServerMessageTransport</c>) and the jobs it enqueues (<c>SqlServerJobStore</c>) while the scope is open are
/// written in it, so they are stored with your data when it commits and never exist if it rolls back: a transactional
/// outbox without one.
/// </summary>
/// <remarks>
/// <para>
/// The scope flows with the async call: code awaited inside it, such as <c>IMessageClient.SendAsync</c> or
/// <c>IJobClient.EnqueueAsync</c>, writes on <see cref="Connection"/> in <see cref="Transaction"/>. Only those writes join
/// it; receiving, claiming and everything else uses the store's or transport's own connections, which never join an
/// ambient <c>System.Transactions.TransactionScope</c>. A send, publish or enqueue on something that can't join, such
/// as a Redis job store or another transport through <c>ForTopics</c>, throws <see cref="InvalidOperationException"/>
/// instead of happening outside the transaction. The connection must be
/// open, and to the database the store or transport uses: a write through a connection to another database throws
/// <see cref="InvalidOperationException"/>. Don't use the connection for anything else concurrently while a send is in
/// flight; SqlClient connections are not thread safe.
/// </para>
/// <para>
/// <see cref="Begin"/> starts the transaction and commits it with <see cref="CommitAsync"/>, so the scope knows when it
/// commits: workers in this process are woken then, and the in-memory transport and job store of the test harness hold
/// what was written until then and drop it on a rollback, so tests see what production does. A scope over a
/// transaction you began yourself can't tell when it commits: workers see what it wrote at their next poll, and the
/// in-memory transport and job store throw.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// await using var transaction = SqlServerTransactionScope.Begin(connection);
/// await connection.ExecuteAsync("UPDATE orders SET status = 'placed' WHERE id = @id", new { id = orderId }, transaction.Transaction);
/// await messages.PublishAsync(new OrderPlaced(orderId));
/// await jobs.EnqueueAsync(new SendReceipt(orderId));
/// await transaction.CommitAsync();
/// </code>
/// </example>
public sealed class SqlServerTransactionScope : TransactionalScope, IAsyncDisposable
{
    private readonly bool _ownsTransaction;
    private int _completed;

    /// <summary>
    /// Joins <paramref name="transaction"/>, on its connection, until the scope is disposed. You commit or roll it back;
    /// dispose the scope after that.
    /// </summary>
    /// <exception cref="ArgumentException">The transaction has already been committed or rolled back.</exception>
    public SqlServerTransactionScope(SqlTransaction transaction)
        : this(transaction?.Connection ?? throw new ArgumentException("The transaction has no connection: it has been committed or rolled back.", nameof(transaction)), transaction)
    {
    }

    /// <summary>
    /// Writes on <paramref name="connection"/> until the scope is disposed, in <paramref name="transaction"/> when it is
    /// given. Without one, the writes join whatever the connection is enlisted in, such as the ambient
    /// <c>System.Transactions.TransactionScope</c> it was opened in.
    /// </summary>
    public SqlServerTransactionScope(SqlConnection connection, SqlTransaction? transaction = null)
        : this(connection, transaction, ownsTransaction: false)
    {
    }

    private SqlServerTransactionScope(SqlConnection connection, SqlTransaction? transaction, bool ownsTransaction) : base(reportsOutcome: ownsTransaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (transaction is not null && !ReferenceEquals(transaction.Connection, connection))
            throw new ArgumentException("The transaction belongs to another connection.", nameof(transaction));

        Connection = connection;
        Transaction = transaction;
        _ownsTransaction = ownsTransaction;
    }

    /// <summary>
    /// Begins a transaction on <paramref name="connection"/>, which must be open, and opens a scope on it: commit it with
    /// <see cref="CommitAsync"/>; disposing the scope first rolls it back. Call it in the method that sends, not in a
    /// helper it awaits, since the scope ends when the method that opened it returns.
    /// </summary>
    /// <exception cref="InvalidOperationException">The connection is not open.</exception>
    public static SqlServerTransactionScope Begin(SqlConnection connection, IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("Open the connection before beginning a SqlServerTransactionScope on it.");

        return new SqlServerTransactionScope(connection, connection.BeginTransaction(isolationLevel), ownsTransaction: true);
    }

    /// <summary>The scope open in the current async flow, if any.</summary>
    public static new SqlServerTransactionScope? Current => TransactionalScope.Current as SqlServerTransactionScope;

    /// <summary>The connection writes go through.</summary>
    public SqlConnection Connection { get; }

    /// <summary>The transaction writes join, or null to use whatever the connection is enlisted in. Pass it to your own commands.</summary>
    public SqlTransaction? Transaction { get; }

    /// <summary>
    /// Commits the transaction <see cref="Begin"/> started, ends the scope, then wakes this process's workers for the
    /// messages and jobs it stored.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scope didn't begin the transaction, or it has already committed or rolled back.</exception>
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfNotOwned();
        await Transaction!.CommitAsync(cancellationToken).AnyContext();
        await OnCommittedAsync().AnyContext();
    }

    /// <summary>Rolls back the transaction <see cref="Begin"/> started, and ends the scope.</summary>
    /// <exception cref="InvalidOperationException">The scope didn't begin the transaction, or it has already committed or rolled back.</exception>
    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfNotOwned();
        try
        {
            await Transaction!.RollbackAsync(cancellationToken).AnyContext();
        }
        finally
        {
            OnRolledBack();
        }
    }

    /// <summary>Ends the scope; one <see cref="Begin"/> opened is rolled back unless it committed. Does not commit.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_ownsTransaction && Interlocked.Exchange(ref _completed, 1) == 0)
        {
            try
            {
                await Transaction!.RollbackAsync().AnyContext();
            }
            catch (Exception ex) when (ex is InvalidOperationException or SqlException)
            {
                // The connection broke or closed, which rolled the transaction back already.
            }
        }

        if (_ownsTransaction)
            await Transaction!.DisposeAsync().AnyContext();

        Dispose();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsTransaction)
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                try
                {
                    Transaction!.Rollback();
                }
                catch (Exception ex) when (ex is InvalidOperationException or SqlException)
                {
                    // The connection broke or closed, which rolled the transaction back already.
                }
            }

            Transaction!.Dispose();
        }

        base.Dispose(disposing);
    }

    private void ThrowIfNotOwned()
    {
        if (!_ownsTransaction)
            throw new InvalidOperationException("Only a scope opened with SqlServerTransactionScope.Begin commits or rolls back; commit your own transaction yourself.");
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            throw new InvalidOperationException("The transaction has already been committed or rolled back.");
    }

    /// <summary>
    /// The scope to write through for a store or transport on <paramref name="connectionString"/>, or null when none is open.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scope's connection is closed or to another database.</exception>
    internal static SqlServerTransactionScope? For(SqlConnectionStringBuilder connectionString, string component)
    {
        var scope = Current;
        if (scope is null)
            return null;

        if (scope.Connection.State != ConnectionState.Open)
            throw new InvalidOperationException($"The SqlServerTransactionScope's connection must be open for the {component} to write through it.");

        string database = connectionString.InitialCatalog;
        if (database.Length > 0 && !String.Equals(scope.Connection.Database, database, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The SqlServerTransactionScope's connection is to database \"{scope.Connection.Database}\", but the {component} uses \"{database}\". Only writes to the same database can join its transaction.");

        return scope;
    }
}
