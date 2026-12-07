using System;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio;

/// <summary>
/// Runs around every send, publish and job enqueue this app makes, for cross-cutting work such as stamping a tenant
/// or tracking id from the caller's scoped services onto <see cref="OutgoingContext.Headers"/>: the sending side of
/// <see cref="Messaging.IMessageMiddleware"/> and <see cref="Jobs.IJobMiddleware"/>, which restore it. Register it once,
/// with <c>UseOutgoingMiddleware</c> on the messaging or the jobs builder; it covers both.
/// </summary>
/// <remarks>
/// <para>
/// It runs once per call (a batch is one call), before the messages are serialized, inside the caller's DI scope
/// (<see cref="OutgoingContext.Services"/>), from which a middleware class is resolved, so a scoped service it reads is
/// the caller's: the request's for an <see cref="Messaging.IMessageClient"/> or <see cref="Jobs.IJobClient"/> resolved
/// from a request scope, the handler's or job's when the call comes from one, or a new scope for the call otherwise.
/// Middleware registered first runs outermost.
/// </para>
/// <para>
/// It runs for messages an outbox stages too, when they are staged. Throwing fails the call, so nothing is sent; not
/// calling <c>next</c> fails it with <see cref="InvalidOperationException"/>. CRON occurrences, which no caller
/// enqueues, the dispatch of staged messages and the legacy <see cref="Messaging.IMessageBus"/> do not go through it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class TenantHeaderMiddleware(TenantContext tenant) : IOutgoingMiddleware
/// {
///     public Task InvokeAsync(OutgoingContext context, Func&lt;Task&gt; next, CancellationToken cancellationToken)
///     {
///         if (tenant.TenantId is { } tenantId)
///             context.Headers.TryAdd("tenant-id", tenantId);
///
///         return next();
///     }
/// }
///
/// services.AddFoundatioMessaging(m => m.UseOutgoingMiddleware&lt;TenantHeaderMiddleware&gt;());
/// </code>
/// </example>
public interface IOutgoingMiddleware
{
    /// <summary>Runs one call; call <paramref name="next"/> to run the rest of the pipeline and then send or enqueue.</summary>
    /// <param name="context">The call: what it sends or enqueues, its headers, and the caller's services.</param>
    /// <param name="next">Runs the middleware registered after this one, and then the send or enqueue.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    Task InvokeAsync(OutgoingContext context, Func<Task> next, CancellationToken cancellationToken);
}
