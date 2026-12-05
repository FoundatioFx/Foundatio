using System;
using Foundatio.Messaging.Transport;

namespace Foundatio.Messaging;

/// <summary>The wire name and destinations of a message type.</summary>
internal sealed record MessageRoute(Type Type, string Name, string Queue, string Topic, MessageKind Kind = MessageKind.Unspecified)
{
    /// <summary>Throws when <paramref name="kind"/> is not how this route's <see cref="Kind"/> is delivered.</summary>
    public void ThrowIfMisdirected(MessageDestinationKind kind)
    {
        if (Kind == MessageKind.Command && kind == MessageDestinationKind.Topic)
            throw new InvalidOperationException($"{Name} is a command (MessageKind.Command), which goes to one consumer: send it with SendAsync instead of publishing it.");
        if (Kind == MessageKind.Event && kind == MessageDestinationKind.Queue)
            throw new InvalidOperationException($"{Name} is an event (MessageKind.Event), which goes to every subscriber: publish it with PublishAsync instead of sending it.");
    }
}
