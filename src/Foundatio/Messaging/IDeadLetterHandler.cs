using System;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging;

/// <summary>
/// Implemented by a message handler class, next to <see cref="IMessageHandler{T}"/>, to act once when a message it
/// handles is dead-lettered: for example to mark the work the message stood for as failed, as a fault event would.
/// </summary>
/// <remarks>
/// <para>
/// It runs whatever made the message go to the dead-letter queue after the handlers ran: attempts ran out, the
/// exception is one the retry policy does not retry, the retry policy threw, or a handler called
/// <see cref="IMessageContext.DeadLetter"/>. It does not run when the message is retried, when shutdown or a lost
/// lease interrupts the last attempt (the message is delivered again), or when no handler ran: a body that could not
/// be deserialized, or a type no handler takes.
/// </para>
/// <para>
/// It runs before the message moves to the dead-letter queue, on a new instance of the handler from a new DI scope,
/// so a crash in between runs it again when the message is delivered again: make it idempotent. When it throws, the
/// error is logged and the message is dead-lettered anyway. On a shared subscription it runs for each handler of the
/// delivery that implements it.
/// </para>
/// <para>
/// <see cref="IMessageMiddleware"/> runs around it, in the same scope, as it runs around
/// <see cref="IMessageHandler{T}.HandleAsync"/>, so a tenant or tracking id the middleware sets up is set here too.
/// <see cref="IMessageContext.IsDeadLettering"/> is true meanwhile, so a middleware can tell the two apart.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class SubmitBatchHandler(BatchService batches) : IMessageHandler&lt;SubmitBatch&gt;, IDeadLetterHandler&lt;SubmitBatch&gt;
/// {
///     public Task HandleAsync(SubmitBatch message, IMessageContext context, CancellationToken ct) => batches.SubmitAsync(message.BatchId, ct);
///
///     public Task OnDeadLetteredAsync(SubmitBatch message, IMessageContext context, string reason, Exception? exception, CancellationToken ct)
///         => batches.MarkFailedAsync(message.BatchId, reason, ct);
/// }
/// </code>
/// </example>
public interface IDeadLetterHandler<in T> where T : class
{
    /// <summary>Called once when <paramref name="message"/> is about to be dead-lettered.</summary>
    /// <param name="message">The deserialized message.</param>
    /// <param name="context">The context of the delivery that failed; <see cref="IHandlerContext.Attempt"/> is its attempt.</param>
    /// <param name="reason">The dead-letter reason: the last exception's type and message, or the reason passed to <see cref="IMessageContext.DeadLetter"/>.</param>
    /// <param name="exception">
    /// The exception the last attempt threw, or null when a handler or middleware called <see cref="IMessageContext.DeadLetter"/>,
    /// or called <see cref="IMessageContext.Retry"/> on the last attempt (the reason is then "Retry requested").
    /// </param>
    /// <param name="cancellationToken">Cancelled at shutdown or when the message's lease is lost.</param>
    Task OnDeadLetteredAsync(T message, IMessageContext context, string reason, Exception? exception, CancellationToken cancellationToken);
}
