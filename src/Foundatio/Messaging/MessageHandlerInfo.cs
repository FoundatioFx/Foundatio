using System;

namespace Foundatio.Messaging;

/// <summary>A registered message handler, as <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/> sees it.</summary>
public sealed class MessageHandlerInfo
{
    internal MessageHandlerInfo(Type? handlerType, Type messageType, MessageHandlerKind handlerKind, SubscriptionScope? scope)
    {
        HandlerType = handlerType;
        MessageType = messageType;
        HandlerKind = handlerKind;
        Scope = scope;
    }

    /// <summary>The handler class, or null for a delegate handler.</summary>
    public Type? HandlerType { get; }

    /// <summary>The message type it handles. A class that handles several types is one handler per type.</summary>
    public Type MessageType { get; }

    /// <summary>Whether it was registered with <c>AddConsumer</c> or <c>AddSubscriber</c>.</summary>
    public MessageHandlerKind HandlerKind { get; }

    /// <summary>
    /// A subscriber's scope, from its options (a factory's too, which runs before the predicates; the default,
    /// <see cref="SubscriptionScope.Service"/>, when that factory throws):
    /// <see cref="SubscriptionScope.Instance"/> for one that gets every copy in every process, such as a local cache
    /// invalidation, and <see cref="SubscriptionScope.Service"/> for one that shares a durable subscription. Null for a
    /// consumer.
    /// </summary>
    public SubscriptionScope? Scope { get; }

    /// <inheritdoc />
    public override string ToString() => $"{HandlerType?.Name ?? "delegate"} ({MessageType.Name}, {HandlerKind})";
}
