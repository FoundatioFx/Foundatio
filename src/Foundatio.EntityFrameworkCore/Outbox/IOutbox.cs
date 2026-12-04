using Microsoft.EntityFrameworkCore;

namespace Foundatio.Messaging;

/// <summary>
/// Makes a DbContext's transaction the <see cref="TransactionalScope"/> of what you send, publish and enqueue: inside
/// <see cref="Begin"/>, <see cref="IMessageClient"/> sends and publishes and <c>IJobClient</c> enqueues are stored with
/// your changes when you save, and sent or created once the save, or the transaction around it, commits. A rollback, or
/// never saving, sends and creates nothing. Registered by <c>UseOutbox&lt;TContext&gt;()</c>.
/// </summary>
/// <example>
/// <code>
/// public sealed class SubmitOrderHandler(AppDbContext db, IOutbox outbox, IMessageClient messages, IJobClient jobs) : IMessageHandler&lt;SubmitOrder&gt;
/// {
///     public async Task HandleAsync(SubmitOrder command, IMessageContext context, CancellationToken cancellationToken)
///     {
///         using var scope = outbox.Begin(db);
///         var order = await db.Orders.FindAsync([command.OrderId], cancellationToken);
///         order!.Status = OrderStatus.Submitted;
///         await messages.PublishAsync(new OrderSubmitted(order.Id), cancellationToken: cancellationToken);
///         await jobs.EnqueueAsync(new SendReceipt(order.Id), cancellationToken: cancellationToken);
///         await db.SaveChangesAsync(cancellationToken);   // the change, the event and the job commit together
///     }
/// }
/// </code>
/// </example>
public interface IOutbox
{
    /// <summary>
    /// Opens a scope, until it is disposed, in which sends, publishes and job enqueues are added to <paramref name="db"/>'s
    /// change tracker, to be stored by its next <c>SaveChanges</c>, whichever transport and job store they go to. Each
    /// message is validated, routed and serialized at once, through the app's client decorators, so mistakes throw
    /// there and the message keeps the correlation id, trace context and headers of that moment; the returned message
    /// and job ids are the ones they are sent and created with. A staged job's handle finds nothing until the job is
    /// created; a waiting job with the same deduplication key then takes its place.
    /// </summary>
    /// <remarks>
    /// Open it in the method that sends, not in a helper it awaits: like <see cref="System.Transactions.TransactionScope"/>,
    /// it flows into the code it awaits and ends when the method that opened it returns.
    /// </remarks>
    /// <param name="db">A context whose model maps the outbox (<c>modelBuilder.AddFoundatioOutbox()</c>), on the same database as the context passed to <c>UseOutbox&lt;TContext&gt;()</c>.</param>
    /// <exception cref="System.InvalidOperationException"><paramref name="db"/>'s model doesn't map the outbox.</exception>
    TransactionalScope Begin(DbContext db);
}
