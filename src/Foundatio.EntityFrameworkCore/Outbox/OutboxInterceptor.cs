using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Foundatio.EntityFrameworkCore;

/// <summary>
/// The outbox's interceptor, which <c>UseOutbox&lt;TContext&gt;()</c> adds to the context's options after the app's own. It
/// acts only after a save and after a transaction commits or rolls back, to wake the dispatcher; it never reads or
/// changes the change tracker or what a save writes. A check that an interceptor of the app's runs last, or sees every
/// change, can skip it: <c>interceptors.Where(i => i is not OutboxInterceptor)</c>.
/// </summary>
public sealed class OutboxInterceptor : SaveChangesInterceptor, IDbTransactionInterceptor
{
    private readonly DbContextOutbox _outbox;

    internal OutboxInterceptor(DbContextOutbox outbox)
    {
        _outbox = outbox;
    }

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is { } context)
            _outbox.OnSaved(context);

        return result;
    }

    /// <inheritdoc />
    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context)
            _outbox.OnSaved(context);

        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (eventData.Context is { } context)
            _outbox.OnCommitted(context);
    }

    /// <inheritdoc />
    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionCommitted(transaction, eventData);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (eventData.Context is { } context)
            _outbox.OnRolledBack(context);
    }

    /// <inheritdoc />
    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }
}
