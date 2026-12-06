using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Foundatio.Messaging.Transport;

/// <summary>What a <see cref="MessageDestination"/> sends to.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MessageDestinationKind>))]
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public enum MessageDestinationKind
{
    /// <summary>A queue: one receiver handles each message.</summary>
    Queue,

    /// <summary>A topic: every subscription gets a copy.</summary>
    Topic,

    /// <summary>One durable subscription of a topic, without copying to the topic's other subscriptions.</summary>
    Subscription
}

/// <summary>
/// Where a message is sent: a queue (one consumer handles it), a topic (every subscription gets a copy), or a single
/// durable subscription of a topic (for example to replay its dead letters). Names contain only
/// letters, digits, '.', '_' and '-'.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public sealed record MessageDestination
{
    private MessageDestination(MessageDestinationKind kind, string name, string? topic)
    {
        TransportNames.Validate(name, nameof(name));
        if (topic is not null)
            TransportNames.Validate(topic, nameof(topic));

        Kind = kind;
        Name = name;
        TopicName = topic;
    }

    /// <summary>Whether this is a queue, a topic or one subscription of a topic.</summary>
    public MessageDestinationKind Kind { get; }

    /// <summary>
    /// The queue's, the topic's or the subscription's name: for a subscription, the same <see cref="MessageSource.Name"/>
    /// as the <see cref="MessageSource.Subscription"/> it delivers to.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The topic of a <see cref="MessageDestinationKind.Topic"/> destination (its <see cref="Name"/>) or of a
    /// <see cref="MessageDestinationKind.Subscription"/> one, as <see cref="MessageSource.Topic"/>; null for a queue.
    /// </summary>
    public string? TopicName { get; }

    /// <summary>The queue <paramref name="name"/>.</summary>
    public static MessageDestination Queue(string name) => new(MessageDestinationKind.Queue, name, null);
    /// <summary>The topic <paramref name="name"/>, which copies each message to all of its subscriptions.</summary>
    public static MessageDestination Topic(string name) => new(MessageDestinationKind.Topic, name, name);

    /// <summary>
    /// One durable subscription of <paramref name="topic"/>: the same subscription that
    /// <see cref="MessageSource.Subscription"/> receives from, with the same <see cref="TopicName"/> and <see cref="Name"/>.
    /// </summary>
    public static MessageDestination Subscription(string topic, string name) => new(MessageDestinationKind.Subscription, name, topic);

    /// <summary>The destination that delivers to <paramref name="source"/>: a queue, or a durable subscription.</summary>
    public static MessageDestination For(MessageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Kind switch
        {
            MessageSourceKind.Queue => Queue(source.Name),
            MessageSourceKind.Subscription => Subscription(source.Topic!, source.Name),
            _ => throw new ArgumentException($"Messages cannot be sent directly to a {source.Kind} source.", nameof(source))
        };
    }

    /// <summary>
    /// The destination <see cref="IMessageTransport.GetCapabilities"/> is asked with for <paramref name="source"/>: the
    /// one that delivers to a queue or durable subscription, the topic of an instance subscription, and that of the
    /// source a dead-letter source belongs to.
    /// </summary>
    internal static MessageDestination ForCapabilities(MessageSource source) => source.Kind switch
    {
        MessageSourceKind.InstanceSubscription => Topic(source.Topic!),
        MessageSourceKind.DeadLetter => ForCapabilities(source.DeadLetterOf!),
        _ => For(source)
    };

    /// <summary>Returns <c>queue:name</c>, <c>topic:name</c> or <c>subscription:topic/name</c>, for logs.</summary>
    public override string ToString() => Kind == MessageDestinationKind.Subscription
        ? $"subscription:{TopicName}/{Name}"
        : $"{Kind.ToString().ToLowerInvariant()}:{Name}";
}
