using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging;

/// <summary>
/// Runs the app's <see cref="IOutgoingMiddleware"/> around every send and publish of <paramref name="inner"/>, in
/// <paramref name="scope"/>, the scope the client was resolved from (null for the root provider).
/// </summary>
internal sealed class OutgoingMessageClient(IMessageClient inner, OutgoingPipeline pipeline, IServiceProvider? scope) : IMessageClient
{
    public Task<string> SendAsync<T>(T message, SendOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        return pipeline.InvokeAsync(OutgoingKind.Send, [message], null, null, options?.Headers, scope,
            headers => inner.SendAsync(message, WithHeaders(options, headers), cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<string>> SendBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, SendOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        var items = ToList(messages);
        return pipeline.InvokeAsync(OutgoingKind.Send, items, null, null, options?.Headers, scope,
            headers => inner.SendBatchAsync(items, keys, WithHeaders(options, headers), cancellationToken), cancellationToken);
    }

    public Task<string> PublishAsync<T>(T message, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        return pipeline.InvokeAsync(OutgoingKind.Publish, [message], null, null, options?.Headers, scope,
            headers => inner.PublishAsync(message, WithHeaders(options, headers), cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<string>> PublishBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        var items = ToList(messages);
        return pipeline.InvokeAsync(OutgoingKind.Publish, items, null, null, options?.Headers, scope,
            headers => inner.PublishBatchAsync(items, keys, WithHeaders(options, headers), cancellationToken), cancellationToken);
    }

    public Task<IAsyncDisposable> SubscribeAsync<T>(Func<T, IMessageContext, CancellationToken, Task> handler, SubscriptionOptions? options = null, CancellationToken cancellationToken = default) where T : class
        => inner.SubscribeAsync(handler, options, cancellationToken);

    private static IReadOnlyList<T> ToList<T>(IEnumerable<T> messages) where T : class
    {
        ArgumentNullException.ThrowIfNull(messages);
        return messages as IReadOnlyList<T> ?? messages.ToList();
    }

    private static SendOptions? WithHeaders(SendOptions? options, IReadOnlyDictionary<string, string>? headers)
        => headers is null && options?.Headers is null ? options : options is null ? new SendOptions { Headers = headers } : options with { Headers = headers };

    private static PublishOptions? WithHeaders(PublishOptions? options, IReadOnlyDictionary<string, string>? headers)
        => headers is null && options?.Headers is null ? options : options is null ? new PublishOptions { Headers = headers } : options with { Headers = headers };
}
