namespace Foundatio.Messaging;

/// <summary>How a message handler was registered.</summary>
public enum MessageHandlerKind
{
    /// <summary>With <c>AddConsumer</c>: handles sent messages, competing with the other replicas.</summary>
    Consumer,

    /// <summary>With <c>AddSubscriber</c>: handles published events on a subscription.</summary>
    Subscriber
}
