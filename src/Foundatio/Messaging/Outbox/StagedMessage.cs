using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Foundatio.Messaging.Transport;

namespace Foundatio.Messaging.Outbox;

/// <summary>
/// A message, or a job enqueue, an <see cref="IOutboxStore"/> keeps until it is dispatched: what <see cref="IMessageClient"/>
/// would have handed the transport, or <c>IJobClient</c> the job store, when it was written in a
/// <see cref="TransactionalScope"/>, validated, routed, serialized, with its headers (message type, correlation id,
/// trace context, and any a client decorator added) captured at that moment. A store keeps every property as it was
/// given and returns it unchanged; only Foundatio's dispatcher interprets them.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public sealed record StagedMessage
{
    /// <summary>The message id, at most <see cref="OutgoingMessage.MaxIdLength"/> characters; sent unchanged every time the message is dispatched.</summary>
    public required string Id { get; init; }

    /// <summary>
    /// Where it goes: <c>queue:name</c> for a send, <c>topic:name</c> for a publish, <c>job:name</c>
    /// for a job enqueue.
    /// </summary>
    public required string Destination { get; init; }

    /// <summary>The message's type name, as <see cref="KnownHeaders.MessageType"/> carries it, or the job's name; for diagnostics.</summary>
    public required string MessageType { get; init; }

    /// <summary>The serialized message, or the job's serialized arguments.</summary>
    public required ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>The headers to send, including the ones Foundatio sets.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = EmptyHeaders.Instance;

    /// <summary>The transport's <see cref="OutgoingMessage.DeliverAt"/>: do not deliver before this time.</summary>
    public DateTimeOffset? DeliverAt { get; init; }

    /// <summary>When the message's time to live ends. A message still in the outbox then is dropped instead of sent.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>See <see cref="OutgoingMessage.GroupKey"/>.</summary>
    public string? GroupKey { get; init; }

    /// <summary>See <see cref="OutgoingMessage.DeduplicationId"/>.</summary>
    public string? DeduplicationId { get; init; }

    /// <summary>When the message was sent through the outbox, on the application's clock.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>How many times it has been claimed, including the claim that returned it. Set by the store.</summary>
    public int Attempts { get; init; }
}
