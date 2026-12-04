using System;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging;

/// <summary>
/// Runs around every message handler registered with <c>AddConsumer</c> or <c>AddSubscriber</c>, or subscribed with
/// <see cref="IEventSubscriber.SubscribeAsync{T}"/>, for cross-cutting work such as restoring a tenant, a tracking id or a log scope from <see cref="IHandlerContext.Headers"/>, without a
/// handler base class. Register it with <see cref="FoundatioMessagingBuilder.UseMiddleware{TMiddleware}"/>.
/// </summary>
/// <remarks>
/// <para>
/// It runs once per handler and delivery, inside the handler's DI scope (<see cref="IHandlerContext.Services"/>), so a
/// scoped service it sets up is the one the handler gets. Middleware registered first runs outermost.
/// </para>
/// <para>
/// What it does decides the outcome as the handler's own code would: throwing counts as a failed attempt and is
/// retried by the retry policy, returning without calling <c>next</c> skips the handler and completes the message,
/// and <see cref="IMessageContext.DeadLetter"/> or <see cref="IMessageContext.Retry"/> settle it so when it returns.
/// The legacy <see cref="IMessageBus"/> subscribers of <c>AddLegacyMessageBus()</c> do not go through it.
/// </para>
/// <para>
/// It also runs around <see cref="IDeadLetterHandler{T}.OnDeadLetteredAsync"/> when a message is dead-lettered, once
/// per handler that implements it, in that call's scope. <see cref="IMessageContext.IsDeadLettering"/> is then true
/// and <c>next</c> calls the dead-letter handler. The message is dead-lettered whatever the middleware does: throwing
/// is logged, not calling <c>next</c> skips the dead-letter handler, and <see cref="IMessageContext.DeadLetter"/> and
/// <see cref="IMessageContext.Retry"/> have no effect. A middleware that records messages as processed, for
/// idempotency, should not record one that is being dead-lettered.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class TenantMiddleware(TenantContext tenant) : IMessageMiddleware
/// {
///     public Task InvokeAsync(object message, IMessageContext context, Func&lt;Task&gt; next, CancellationToken cancellationToken)
///     {
///         tenant.TenantId = context.Headers.GetValueOrDefault("tenant-id");
///         return next();
///     }
/// }
/// </code>
/// </example>
public interface IMessageMiddleware
{
    /// <summary>Handles one delivery of <paramref name="message"/>; call <paramref name="next"/> to run the rest of the pipeline and then the handler.</summary>
    /// <param name="message">The deserialized message the handler receives.</param>
    /// <param name="context">The delivery's context, the same one the handler gets.</param>
    /// <param name="next">Runs the middleware registered after this one, and then the handler.</param>
    /// <param name="cancellationToken">The handler's token: cancelled at shutdown or when the message's lease is lost.</param>
    Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken cancellationToken);
}
