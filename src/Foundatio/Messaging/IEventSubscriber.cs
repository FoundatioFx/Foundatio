using System;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging;

/// <summary>
/// Subscribes to published events at runtime, for as long as the caller needs them, such as pushing them to connected
/// clients or invalidating local state. Handlers registered with <c>AddSubscriber</c> need none of this: the host
/// subscribes them when it starts.
/// </summary>
/// <example>
/// <code>
/// await using var subscription = await subscriber.SubscribeAsync&lt;OrderPlaced&gt;((order, context, ct) => hub.NotifyAsync(order, ct));
/// </code>
/// </example>
public interface IEventSubscriber
{
    /// <summary>
    /// Subscribes <paramref name="handler"/> to <typeparamref name="T"/>'s topic until the returned subscription is
    /// disposed. By default every instance receives a copy (<see cref="SubscriptionScope.Instance"/>); a
    /// <see cref="SubscriptionScope.Service"/> subscription shares the service's durable subscription instead. The app's
    /// <see cref="IMessageMiddleware"/> runs around <paramref name="handler"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> is a command (<see cref="MessageKind.Command"/>), which is sent and never published.</exception>
    Task<IAsyncDisposable> SubscribeAsync<T>(Func<T, IMessageContext, CancellationToken, Task> handler, SubscriptionOptions? options = null, CancellationToken cancellationToken = default) where T : class;
}
