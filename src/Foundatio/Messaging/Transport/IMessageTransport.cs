using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// The contract a message broker implements to plug into Foundatio messaging.
/// </summary>
/// <remarks>
/// A transport only moves bytes: it sends to queues and topics, hands out leased deliveries, and settles them.
/// Serialization, routing, retries, backoff, dead-letter decisions, concurrency, lease renewal and graceful
/// shutdown are all handled by Foundatio. Implementations are verified by <c>MessageTransportTestsBase</c> in
/// Foundatio.TestHarness.
/// <para>
/// All members must be safe to call concurrently. Disposing the transport closes its receivers; their unsettled
/// messages are delivered again. Names are validated to letters, digits, '.', '_' and '-'; shorten or hash them
/// if the broker needs to.
/// </para>
/// </remarks>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface IMessageTransport : IAsyncDisposable
{
    /// <summary>What this transport supports natively. Foundatio adapts its behavior to these values.</summary>
    TransportCapabilities Capabilities { get; }

    /// <summary>
    /// What this transport supports for one destination, for a transport whose queues or topics differ (SQS with some
    /// of them FIFO). Foundatio asks with the destination of each send and publish, and, for a source, with the
    /// destination that delivers to it: <see cref="MessageDestination.For"/> for a queue or durable subscription, the
    /// topic for an instance subscription, and that of the source it belongs to for a dead-letter source. Every
    /// destination must accept what <see cref="Capabilities"/> declares. Defaults to <see cref="Capabilities"/>.
    /// </summary>
    TransportCapabilities GetCapabilities(MessageDestination destination) => Capabilities;

    /// <summary>
    /// Sends messages to a queue, publishes them to a topic, or sends them to one durable subscription of a topic.
    /// Sending to a queue or subscription must not lose messages because it does not exist yet; publishing to a
    /// topic with no subscriptions may discard them. A message sent to a subscription reaches only that
    /// subscription, not the topic's others. A send to a subscription creates it, as opening a receiver does, so it
    /// gets copies of messages published afterwards. A send of no messages does nothing.
    /// </summary>
    /// <remarks>
    /// Throw if any message could not be sent; messages before the failure may already have been sent. Remember a
    /// <see cref="OutgoingMessage.DeduplicationId"/> only for a message that was sent: when the call throws, forget the
    /// ids of the messages it did not send, or the caller's retry would be dropped as a duplicate and the message lost.
    /// Throw <see cref="MessageTooLargeException"/> for a message over <see cref="TransportCapabilities.MaxMessageSize"/>.
    /// </remarks>
    Task SendAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the durable subscription <paramref name="subscription"/> of its topic, as opening a receiver would, so it
    /// gets copies of messages published afterwards, without receiving from it, joining it or touching its messages.
    /// Creating one that exists changes nothing. Foundatio calls it to provision a subscription for a service that has
    /// not started yet.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="subscription"/> is not a <see cref="MessageSourceKind.Subscription"/> source.</exception>
    Task EnsureSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a receiver for a queue, subscription or dead-letter queue, creating the source if needed. Return once the
    /// receiver can deliver: its first <see cref="IMessageReceiver.ReceiveAsync"/> must return messages already in
    /// the source, so wait for the broker to assign it (for example a consumer group join) before returning. A new
    /// subscription gets copies of messages published after it is created, not earlier ones.
    /// </summary>
    Task<IMessageReceiver> CreateReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a queue or durable subscription with its pending messages and dead letters, or, for a
    /// <see cref="MessageSourceKind.DeadLetter"/> source, only the dead letters. Succeeds when the source does not
    /// exist. Close its receivers first: a transport may refuse, throwing <see cref="MessageBusException"/> and keeping
    /// the source's messages, while a receiver is open on the source in any process. Receiving from the source again
    /// creates it anew; a deleted subscription does not get copies of messages published before then. Deduplication
    /// state may outlive the delete. When the delete goes ahead, a receiver still open on the source, in any process,
    /// may keep delivering its older messages, and must then keep receiving or fault (see <see cref="IMessageReceiver"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The source is an instance subscription; dispose its receiver instead.</exception>
    Task DeleteAsync(MessageSource source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the messages in a queue or durable subscription, as the broker reports them. Return null for a source
    /// the transport cannot count, such as an instance subscription; within the result, leave a count null when the
    /// broker does not report it. A source that does not exist yet counts as empty. The counts may be approximate
    /// and lag sends and settlements by a few seconds. Keep the call cheap and never wait for in-flight work to settle:
    /// a dashboard may call it every few seconds for every source.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The source is a dead-letter source; its count is <see cref="MessageSourceStats.DeadLettered"/> of the source it belongs to.
    /// </exception>
    Task<MessageSourceStats?> GetStatsAsync(MessageSource source, CancellationToken cancellationToken = default);

    /// <summary>
    /// The broker's names for a queue or durable subscription (never another kind of source), for
    /// <see cref="IMessageAdmin.GetAddressAsync"/>. Implement it when the transport shortens, hashes or prefixes names, so
    /// operators can find what it created. Create nothing; leave URLs and resource ids null for what does not exist
    /// yet. Defaults to null: the transport does not report its names.
    /// </summary>
    Task<MessageSourceAddress?> GetAddressAsync(MessageSource source, CancellationToken cancellationToken = default) => Task.FromResult<MessageSourceAddress?>(null);
}
