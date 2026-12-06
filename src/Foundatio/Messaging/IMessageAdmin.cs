using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;

namespace Foundatio.Messaging;

/// <summary>
/// Operations for people rather than handlers: count a source's messages, inspect and replay dead letters, and remove
/// queues or subscriptions that are no longer used. Works on every transport.
/// </summary>
/// <example>
/// <code>
/// var source = admin.GetSubscription&lt;OrderPlaced&gt;();   // this service's subscription to the event
/// var failed = await admin.PeekDeadLettersAsync(source);
/// int replayed = await admin.ReplayDeadLettersAsync(source);
/// </code>
/// </example>
public interface IMessageAdmin
{
    /// <summary>
    /// The queues and durable subscriptions this app's registered handlers receive from, named as the transport sees
    /// them. Instance subscriptions are left out: they have no dead letters, and the transport names them.
    /// </summary>
    IReadOnlyList<MessageSource> GetSources();

    /// <summary>The queue messages of type <typeparamref name="T"/> are sent to, following this app's routing (<c>MapMessage</c> and <see cref="MessageAttribute"/>).</summary>
    MessageSource GetQueue<T>() where T : class;

    /// <summary>
    /// The durable subscription named <paramref name="name"/> to the topic messages of type <typeparamref name="T"/>
    /// are published to; by default the subscription of this service, which <c>AddSubscriber</c> uses unless its
    /// options name another.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="name"/> is null and no service name is set, on a transport that needs one.
    /// </exception>
    MessageSource GetSubscription<T>(string? name = null) where T : class;

    /// <summary>Like <see cref="GetQueue{T}"/>, for a message type found at runtime.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="messageType"/> is null.</exception>
    MessageSource GetQueue(Type messageType);

    /// <summary>Like <see cref="GetSubscription{T}"/>, for a message type found at runtime.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="messageType"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="name"/> is null and no service name is set, on a transport that needs one.
    /// </exception>
    MessageSource GetSubscription(Type messageType, string? name = null);

    /// <summary>
    /// The name of the transport that carries <paramref name="source"/>, as the <c>messaging.system</c> of its metrics
    /// and traces: the OpenTelemetry name of its broker (<c>kafka</c>, <c>rabbitmq</c>, <c>aws_sqs</c>, <c>servicebus</c>),
    /// or the lowercase name of its class without <c>MessageTransport</c> (<c>redis</c>, <c>azurestoragequeue</c>,
    /// <c>inmemory</c>). A queue is on the queue transport, a subscription of either scope on the one
    /// <see cref="FoundatioMessagingBuilder.ForTopics"/> set, if any, and a dead-letter source on its source's. Lets a
    /// test check how the app's messaging is configured, for example
    /// <c>Assert.Equal("redis", admin.GetTransportName(admin.GetSubscription&lt;OrderPlaced&gt;()))</c>.
    /// </summary>
    string GetTransportName(MessageSource source);

    /// <summary>
    /// The broker's names for a queue or durable subscription, its dead-letter queue and its topic, as the transport
    /// maps Foundatio's names to them, for infrastructure that refers to them (an autoscaler, alarms, access policies).
    /// Creates nothing: URLs and resource ids are null for what does not exist yet. A dead-letter source returns the
    /// address of the source it belongs to. Returns null for an instance subscription, whose names the transport makes
    /// up per receiver, and on a transport that does not report its names.
    /// </summary>
    Task<MessageSourceAddress?> GetAddressAsync(MessageSource source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the messages of a queue or durable subscription that are queued, delayed, in flight and dead-lettered, as
    /// the transport reports them. The counts are approximate and may lag sends and settlements by a few seconds; each is
    /// null when the transport cannot tell. Returns null when the transport cannot count the source at all, as with
    /// instance subscriptions on most transports. A source that does not exist yet counts as empty.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="source"/> is a dead-letter source; read <see cref="MessageSourceStats.DeadLettered"/> of the source it belongs to.
    /// </exception>
    Task<MessageSourceStats?> GetStatsAsync(MessageSource source, CancellationToken cancellationToken = default);

    /// <summary>Returns up to <paramref name="max"/> dead letters of a queue or durable subscription, leaving them in place.</summary>
    Task<IReadOnlyList<DeadLetterMessage>> PeekDeadLettersAsync(MessageSource source, int max = 20, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns up to <paramref name="max"/> dead letters of a queue or durable subscription after the first
    /// <paramref name="skip"/>, leaving them in place: a page of them. Peeking receives <paramref name="skip"/> plus
    /// <paramref name="max"/> messages and releases them, so later pages cost more.
    /// </summary>
    /// <remarks>
    /// Pages follow the dead-letter queue's order, which every transport but SQS keeps between calls; on SQS, whose
    /// order is approximate, pages may overlap or miss messages. A transport that limits how many messages one receiver
    /// holds ends the page there (Kafka: 1,000).
    /// </remarks>
    Task<IReadOnlyList<DeadLetterMessage>> PeekDeadLettersAsync(MessageSource source, int skip, int max, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves every dead letter, or up to <paramref name="max"/> of them, back to the queue or subscription they came
    /// from, where they are handled again as new deliveries. A replayed subscription message goes only to that
    /// subscription.
    /// </summary>
    /// <param name="source">The queue or durable subscription whose dead letters to replay.</param>
    /// <param name="max">The most to replay; null, the default, replays them all.</param>
    /// <param name="cancellationToken">Stops replaying; the messages replayed so far stay replayed.</param>
    /// <remarks>
    /// Messages move in batches the size of the transport's receive batch. Each dead letter is replayed at most once
    /// per call: one that fails again and is dead-lettered again while the call runs is held until it returns, so a
    /// handler that still fails doesn't keep the call going.
    /// </remarks>
    /// <returns>The number of messages replayed.</returns>
    Task<int> ReplayDeadLettersAsync(MessageSource source, int? max = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the dead letter with id <paramref name="messageId"/> back to the queue or subscription it came from, like
    /// <see cref="ReplayDeadLettersAsync"/>. Looks through up to 10,000 dead letters for it, holding the others until
    /// it returns. If the dead-letter queue holds the message twice, only the first copy is replayed.
    /// </summary>
    /// <returns>Whether a dead letter with that id was found and replayed.</returns>
    /// <exception cref="MessageBusException">
    /// The first 10,000 dead letters do not include it, or the transport removes messages only in order
    /// (<see cref="TransportCapabilities.InOrderCompletion"/>: Kafka).
    /// </exception>
    Task<bool> ReplayDeadLetterAsync(MessageSource source, string messageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the dead letter with id <paramref name="messageId"/>, such as a poison message that should never run.
    /// Looks through up to 10,000 dead letters for it, holding the others until it returns. If the dead-letter queue
    /// holds the message twice, only the first copy is deleted.
    /// </summary>
    /// <returns>Whether a dead letter with that id was found and deleted.</returns>
    /// <exception cref="MessageBusException">
    /// The first 10,000 dead letters do not include it, or the transport removes messages only in order
    /// (<see cref="TransportCapabilities.InOrderCompletion"/>: Kafka).
    /// </exception>
    Task<bool> DeleteDeadLetterAsync(MessageSource source, string messageId, CancellationToken cancellationToken = default);

    /// <summary>Deletes every dead letter of a queue or durable subscription.</summary>
    Task PurgeDeadLettersAsync(MessageSource source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a queue or durable subscription with its pending messages and dead letters, for example the
    /// subscription of a service that was removed. Stop its handlers first; handling it again recreates it.
    /// </summary>
    Task DeleteAsync(MessageSource source, CancellationToken cancellationToken = default);
}
