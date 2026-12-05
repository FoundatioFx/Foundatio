namespace Foundatio;

/// <summary>What an <see cref="OutgoingContext"/> is about to do.</summary>
public enum OutgoingKind
{
    /// <summary>Send commands to their queue: <see cref="Messaging.IMessageClient.SendAsync{T}"/> or a batch.</summary>
    Send,

    /// <summary>Publish events to their topic: <see cref="Messaging.IMessageClient.PublishAsync{T}"/> or a batch.</summary>
    Publish,

    /// <summary>Enqueue a durable job: one of the <see cref="Jobs.IJobClient"/> enqueue methods.</summary>
    Enqueue
}
