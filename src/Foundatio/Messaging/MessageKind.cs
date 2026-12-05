using System.Text.Json.Serialization;

namespace Foundatio.Messaging;

/// <summary>
/// Whether a message type is a command, sent to one consumer, or an event, published to every subscribing service.
/// Declare it where producers see the type, with <see cref="MessageAttribute.Kind"/>, <c>MapMessage</c> or
/// <see cref="MessageConventions.Kind"/>, and the wrong call throws in every process, including one that only sends.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<MessageKind>))]
public enum MessageKind
{
    /// <summary>Not declared: the type may be sent or published.</summary>
    Unspecified,

    /// <summary>Sent with <see cref="IMessageClient.SendAsync{T}"/> to one consumer. Publishing it, or subscribing to it, throws.</summary>
    Command,

    /// <summary>Published with <see cref="IMessageClient.PublishAsync{T}"/> to every subscribing service. Sending it, or consuming it, throws.</summary>
    Event
}
