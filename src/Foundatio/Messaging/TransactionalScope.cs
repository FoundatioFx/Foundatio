using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Outbox;
using Foundatio.Utility;

namespace Foundatio.Messaging;

/// <summary>
/// The application's database transaction, made ambient for the code awaited inside it: the sends and publishes of
/// <see cref="IMessageClient"/> and the enqueues of <c>IJobClient</c> made while it is open commit with the
/// transaction, and never happen if it rolls back. Opened by a provider, then used with the usual clients:
/// Foundatio.EntityFrameworkCore's <c>IOutbox.Begin(db)</c> stores them in a DbContext's outbox table, for every
/// transport and job store; Foundatio.SqlServer's <c>SqlServerTransactionScope</c> writes them in your SQL Server
/// transaction, when the SQL Server transport and job store carry them.
/// </summary>
/// <remarks>
/// <para>
/// A write that can't join the transaction throws <see cref="InvalidOperationException"/> instead of happening at once
/// outside it: for example a publish on another transport through <c>ForTopics</c>, or an enqueue on a Redis job store
/// inside a <c>SqlServerTransactionScope</c>. The in-memory transport and job store, and so the test harness, hold such
/// writes until the transaction commits and drop them if it rolls back, when the scope reports its outcome
/// (<c>SqlServerTransactionScope.Begin</c> does). The original <see cref="IMessageBus"/> never joins: its publishes, such
/// as <c>HybridCacheClient</c>'s invalidations, are sent at once, as before.
/// </para>
/// <para>
/// The scope flows with the async call, like <see cref="System.Transactions.TransactionScope"/>: open it in the method
/// that sends, since one opened inside an awaited method ends when that method returns. Disposing it ends it; it neither
/// commits nor rolls back what the application's transaction holds. Scopes nest, and the innermost one applies.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using (outbox.Begin(db))   // Foundatio.EntityFrameworkCore
/// {
///     order.Status = OrderStatus.Submitted;
///     await messages.PublishAsync(new OrderSubmitted(order.Id));
///     await jobs.EnqueueAsync(new SendReceipt(order.Id));
///     await db.SaveChangesAsync();   // the change, the event and the job commit together
/// }
/// </code>
/// </example>
public abstract class TransactionalScope : IDisposable
{
    private static readonly AsyncLocal<TransactionalScope?> _current = new();
    private readonly TransactionalScope? _previous;
    private readonly bool _reportsOutcome;
    private readonly object _lock = new();
    private List<Func<Task>>? _afterCommit;
    private int _state;

    /// <summary>Opens the scope in the current async flow, until it is disposed.</summary>
    /// <param name="reportsOutcome">
    /// True when the scope calls <see cref="OnCommittedAsync"/> once the transaction commits and <see cref="OnRolledBack"/>
    /// when it doesn't, so writes can wait for the commit (<see cref="TryAfterCommit"/>).
    /// </param>
    [Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
    protected TransactionalScope(bool reportsOutcome = false)
    {
        _reportsOutcome = reportsOutcome;
        _previous = _current.Value;
        _current.Value = this;
    }

    /// <summary>
    /// The scope open in the current async flow, or null. A scope that has ended is never current, even in work it
    /// started, such as a timer created inside it.
    /// </summary>
    public static TransactionalScope? Current
    {
        get
        {
            var scope = _current.Value;
            while (scope is { IsEnded: true })
                scope = scope._previous;

            return scope is SuppressedScope ? null : scope;
        }
    }

    /// <summary>
    /// Sends, publishes and enqueues made until the returned scope is disposed don't join the open scope: they happen
    /// at once, whatever its transaction does. For a notification that must go out even if the transaction rolls back.
    /// </summary>
    public static IDisposable Suppress() => new SuppressedScope();

    /// <summary>
    /// The writer that stores this scope's messages and job enqueues in the application's unit of work, such as a
    /// DbContext's outbox table, to be dispatched after it commits; null when the transport and job store join the
    /// transaction themselves (<see cref="ITransactionalScopeParticipant"/>).
    /// </summary>
    [Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
    protected virtual IOutboxWriter? Writer => null;

    /// <summary>The <see cref="Writer"/>, for the clients.</summary>
    internal IOutboxWriter? OutboxWriter => Writer;

    /// <summary>Whether the scope has been disposed, or its transaction committed or rolled back.</summary>
    internal bool IsEnded => Volatile.Read(ref _state) != 0;

    /// <summary>Whether <see cref="TryAfterCommit"/> can hold work until the commit.</summary>
    internal bool ReportsOutcome => _reportsOutcome;

    /// <summary>
    /// Runs <paramref name="action"/> once the transaction commits, and never if it rolls back; for work that must not
    /// happen before the commit, such as waking a worker for a message the transaction stored. Returns false, running
    /// nothing, when the scope doesn't report its outcome or has ended.
    /// </summary>
    [Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
    public bool TryAfterCommit(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!_reportsOutcome)
            return false;

        lock (_lock)
        {
            if (IsEnded)
                return false;

            (_afterCommit ??= []).Add(action);
            return true;
        }
    }

    /// <summary>
    /// Call once the transaction committed: ends the scope and runs the <see cref="TryAfterCommit"/> actions in order.
    /// An action's exception is thrown after the others ran.
    /// </summary>
    [Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
    protected async Task OnCommittedAsync()
    {
        List<Func<Task>>? actions;
        lock (_lock)
        {
            if (Interlocked.Exchange(ref _state, 1) != 0)
                return;

            actions = _afterCommit;
            _afterCommit = null;
        }

        Pop();
        if (actions is null)
            return;

        List<Exception>? errors = null;
        foreach (var action in actions)
        {
            try
            {
                await action().AnyContext();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is not null)
            throw errors.Count == 1 ? errors[0] : new AggregateException("Work that waited for the transaction to commit failed.", errors);
    }

    /// <summary>Call when the transaction rolled back, or ended without committing: ends the scope and drops the <see cref="TryAfterCommit"/> actions.</summary>
    [Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
    protected void OnRolledBack()
    {
        lock (_lock)
        {
            Interlocked.Exchange(ref _state, 1);
            _afterCommit = null;
        }

        Pop();
    }

    /// <summary>Ends the scope; later writes in this flow no longer join it. A scope that reports its outcome and has not committed counts as rolled back.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Ends the scope; override to release what the scope owns, and call the base.</summary>
    protected virtual void Dispose(bool disposing)
    {
        OnRolledBack();
    }

    private void Pop()
    {
        if (ReferenceEquals(_current.Value, this))
            _current.Value = _previous;
    }

    private sealed class SuppressedScope : TransactionalScope;
}

/// <summary>
/// Implemented by a transport or job store whose writes join an open <see cref="TransactionalScope"/>'s transaction,
/// such as the SQL Server ones in a <c>SqlServerTransactionScope</c>: it reads <see cref="TransactionalScope.Current"/>
/// when it writes. Clients check it before writing, and throw instead of letting a write that would not join happen.
/// A decorator forwards it to what it wraps.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface ITransactionalScopeParticipant
{
    /// <summary>Whether a send, publish or job creation made now would write in <paramref name="scope"/>'s transaction.</summary>
    bool CanJoin(TransactionalScope scope);
}
