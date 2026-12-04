using System;
using System.Threading;
using Microsoft.Data.SqlClient;

namespace Foundatio.SqlServer;

/// <summary>
/// Makes the jobs Foundatio enqueues (<c>SqlServerJobStore</c>) and the messages it sends and publishes
/// (<c>SqlServerMessageTransport</c>) part of your own SQL Server transaction while the scope is open, so they are
/// stored with your data when it commits and never exist if it rolls back: a transactional outbox without one.
/// </summary>
/// <remarks>
/// <para>
/// The scope flows with the async call: code awaited inside it, such as <c>IMessageClient.SendAsync</c> or
/// <c>IJobClient.EnqueueAsync</c>, writes on <see cref="Connection"/> in <see cref="Transaction"/>. Only those writes join
/// it; receiving, claiming and everything else uses the store's or transport's own connections, which never join an
/// ambient <c>System.Transactions.TransactionScope</c>. The connection must be
/// open, and to the database the store or transport uses: a write through a connection to another database throws
/// <see cref="InvalidOperationException"/>. Don't use the connection for anything else concurrently while a send is in
/// flight; SqlClient connections are not thread safe.
/// </para>
/// <para>
/// Workers in this or another process see an enqueued job or sent message only once the transaction commits, at their
/// next poll; until then it is invisible to them, and an error in the write rolls back the whole transaction.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
/// // ... update your tables on connection/transaction ...
/// using (new SqlServerTransactionScope(transaction))
///     await messages.PublishAsync(new OrderPlaced(orderId));
/// await transaction.CommitAsync();
/// </code>
/// With EF Core, pass <c>(SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction()</c>.
/// </example>
public sealed class SqlServerTransactionScope : IDisposable
{
    private static readonly AsyncLocal<SqlServerTransactionScope?> _current = new();
    private readonly SqlServerTransactionScope? _previous;
    private bool _disposed;

    /// <summary>Joins <paramref name="transaction"/>, on its connection, until the scope is disposed.</summary>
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
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (transaction is not null && !ReferenceEquals(transaction.Connection, connection))
            throw new ArgumentException("The transaction belongs to another connection.", nameof(transaction));

        Connection = connection;
        Transaction = transaction;
        _previous = _current.Value;
        _current.Value = this;
    }

    /// <summary>The scope open in the current async flow, if any.</summary>
    public static SqlServerTransactionScope? Current => _current.Value;

    /// <summary>The connection writes go through.</summary>
    public SqlConnection Connection { get; }

    /// <summary>The transaction writes join, or null to use whatever the connection is enlisted in.</summary>
    public SqlTransaction? Transaction { get; }

    /// <summary>Ends the scope; later writes use the store's or transport's own connections again. Does not commit.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (ReferenceEquals(_current.Value, this))
            _current.Value = _previous;
    }

    /// <summary>
    /// The scope to write through for a store or transport on <paramref name="connectionString"/>, or null when none is open.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scope's connection is closed or to another database.</exception>
    internal static SqlServerTransactionScope? For(SqlConnectionStringBuilder connectionString, string component)
    {
        var scope = _current.Value;
        if (scope is null)
            return null;

        if (scope.Connection.State != System.Data.ConnectionState.Open)
            throw new InvalidOperationException($"The SqlServerTransactionScope's connection must be open for the {component} to write through it.");

        string database = connectionString.InitialCatalog;
        if (database.Length > 0 && !String.Equals(scope.Connection.Database, database, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The SqlServerTransactionScope's connection is to database \"{scope.Connection.Database}\", but the {component} uses \"{database}\". Only writes to the same database can join its transaction.");

        return scope;
    }
}
