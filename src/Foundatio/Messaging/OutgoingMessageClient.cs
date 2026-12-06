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
        return pipeline.InvokeAsync(OutgoingKind.Send, [message], null, null, options?.Headers, options?.GroupKey, scope,
            context => inner.SendAsync(message, WithContext(options, context), cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<string>> SendBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, SendOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        var items = ToList(messages);
        return pipeline.InvokeAsync(OutgoingKind.Send, items, null, null, options?.Headers, options?.GroupKey, scope,
            context => inner.SendBatchAsync(items, keys, WithContext(options, context), cancellationToken), cancellationToken);
    }

    public Task<string> PublishAsync<T>(T message, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        return pipeline.InvokeAsync(OutgoingKind.Publish, [message], null, null, options?.Headers, options?.GroupKey, scope,
            context => inner.PublishAsync(message, WithContext(options, context), cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<string>> PublishBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        var items = ToList(messages);
        return pipeline.InvokeAsync(OutgoingKind.Publish, items, null, null, options?.Headers, options?.GroupKey, scope,
            context => inner.PublishBatchAsync(items, keys, WithContext(options, context), cancellationToken), cancellationToken);
    }

    private static IReadOnlyList<T> ToList<T>(IEnumerable<T> messages) where T : class
    {
        ArgumentNullException.ThrowIfNull(messages);
        return messages as IReadOnlyList<T> ?? messages.ToList();
    }

    /// <summary>The caller's options with the headers and group key the middleware left.</summary>
    private static SendOptions? WithContext(SendOptions? options, OutgoingContext context)
    {
        var headers = context.HeaderValues.Count > 0 ? context.HeaderValues : null;
        if (headers is null && options?.Headers is null && context.GroupKey == options?.GroupKey)
            return options;

        return options is null ? new SendOptions { Headers = headers, GroupKey = context.GroupKey } : options with { Headers = headers, GroupKey = context.GroupKey };
    }

    /// <summary>The caller's options with the headers and group key the middleware left.</summary>
    private static PublishOptions? WithContext(PublishOptions? options, OutgoingContext context)
    {
        var headers = context.HeaderValues.Count > 0 ? context.HeaderValues : null;
        if (headers is null && options?.Headers is null && context.GroupKey == options?.GroupKey)
            return options;

        return options is null ? new PublishOptions { Headers = headers, GroupKey = context.GroupKey } : options with { Headers = headers, GroupKey = context.GroupKey };
    }
}
