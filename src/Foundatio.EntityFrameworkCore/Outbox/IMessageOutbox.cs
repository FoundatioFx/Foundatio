using Microsoft.EntityFrameworkCore;

namespace Foundatio.Messaging;

/// <summary>
/// Sends and publishes messages in a DbContext's transaction: they are stored with your changes when you save, and
/// sent once the save, or the transaction around it, commits. A rollback sends nothing. Registered by
/// <c>UseOutbox&lt;TContext&gt;()</c>; inject it and call <see cref="For"/> in each unit of work.
/// </summary>
/// <example>
/// <code>
/// public sealed class SubmitOrderHandler(AppDbContext db, IMessageOutbox outbox) : IMessageHandler&lt;SubmitOrder&gt;
/// {
///     public async Task HandleAsync(SubmitOrder command, IMessageContext context, CancellationToken cancellationToken)
///     {
///         var order = await db.Orders.FindAsync([command.OrderId], cancellationToken);
///         order!.Status = OrderStatus.Submitted;
///         await outbox.For(db).PublishAsync(new OrderSubmitted(order.Id), cancellationToken: cancellationToken);
///         await db.SaveChangesAsync(cancellationToken);   // the change and the event commit together
///     }
/// }
/// </code>
/// </example>
public interface IMessageOutbox
{
    /// <summary>
    /// A client whose sends and publishes are added to <paramref name="db"/>'s change tracker, to be stored by its next
    /// <c>SaveChanges</c>. Each message is validated, routed and serialized at once, as <see cref="IMessageClient"/>
    /// does, through the app's client decorators, so mistakes throw here and the message keeps the correlation id,
    /// trace context and headers of this moment; the returned id is the one it is sent with. Nothing is sent if the
    /// context is never saved. <see cref="IMessageClient.SubscribeAsync{T}"/> throws <see cref="System.NotSupportedException"/>.
    /// </summary>
    /// <param name="db">A context whose model maps the outbox (<c>modelBuilder.AddFoundatioOutbox()</c>), on the same database as the context passed to <c>UseOutbox&lt;TContext&gt;()</c>.</param>
    /// <exception cref="System.InvalidOperationException"><paramref name="db"/>'s model doesn't map the outbox.</exception>
    IMessageClient For(DbContext db);
}
