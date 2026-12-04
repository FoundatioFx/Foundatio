using System;

namespace Foundatio.Messaging;

/// <summary>A registered message handler, as <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/> sees it.</summary>
public sealed class MessageHandlerInfo
{
    internal MessageHandlerInfo(Type? handlerType, Type messageType, MessageHandlerKind kind)
    {
        HandlerType = handlerType;
        MessageType = messageType;
        Kind = kind;
    }

    /// <summary>The handler class, or null for a delegate handler.</summary>
    public Type? HandlerType { get; }

    /// <summary>The message type it handles. A class that handles several types is one handler per type.</summary>
    public Type MessageType { get; }

    /// <summary>Whether it was registered with <c>AddConsumer</c> or <c>AddSubscriber</c>.</summary>
    public MessageHandlerKind Kind { get; }

    /// <inheritdoc />
    public override string ToString() => $"{HandlerType?.Name ?? "delegate"} ({MessageType.Name}, {Kind})";
}
