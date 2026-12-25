namespace Foundatio;

/// <summary>
/// Lets a queue job read the messaging system and destination of the queue it processes, for tracing tags.
/// </summary>
internal interface IMessagingDiagnostics
{
    /// <summary>
    /// Gets the value of the <c>messaging.system.name</c> tag, for example <c>kafka</c> or <c>rabbitmq</c>.
    /// </summary>
    string MessagingSystem { get; }

    /// <summary>
    /// Gets the value of the <c>messaging.destination.name</c> tag, which is the topic or queue name.
    /// </summary>
    string DestinationName { get; }
}
