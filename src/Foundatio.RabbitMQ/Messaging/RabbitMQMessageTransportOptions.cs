using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Foundatio.Messaging.Transport;

/// <summary>Settings for <see cref="RabbitMQMessageTransport"/>.</summary>
public sealed record RabbitMQMessageTransportOptions
{
    /// <summary>
    /// The broker to connect to, as an <c>amqp://</c> or <c>amqps://</c> URI with credentials and virtual host, for
    /// example "amqp://guest:guest@localhost:5672". Required unless the transport is given a connection.
    /// </summary>
    public string? ConnectionString { get; init; }

    /// <summary>
    /// Hosts to fail over between, as "hostname" or "hostname:port" (brackets around an IPv6 address with a port). The
    /// host in <see cref="ConnectionString"/> is then ignored; its credentials, virtual host and TLS settings still apply.
    /// Each connection tries the hosts in random order, moving on from one that refuses the connection or does not
    /// complete the AMQP handshake within the connection factory's <see cref="ConnectionFactory.HandshakeContinuationTimeout"/>
    /// (10 seconds by default; change it with <see cref="ConfigureConnectionFactory"/>).
    /// </summary>
    public IReadOnlyList<string>? Hosts { get; init; }

    /// <summary>
    /// Prepended to every exchange and queue name, so several environments or applications can share a virtual host.
    /// Letters, digits, '.', '_' and '-' only, and not starting with "amq".
    /// </summary>
    public string Prefix { get; init; } = "foundatio";

    /// <summary>
    /// When true (the default), delayed sends, delayed publishes and delayed retries go through delay queues the
    /// transport declares in the broker, so they survive restarts without any process running. When false the
    /// transport declares no delay support: Foundatio holds retries in-process and rejects delayed sends.
    /// </summary>
    public bool DelayedDelivery { get; init; } = true;

    /// <summary>
    /// The largest message body the broker accepts, its <c>max_message_size</c> (16 MiB by default on RabbitMQ 4).
    /// The transport reserves part of it for headers it moves into the body (see
    /// <see cref="RabbitMQMessageTransport.Capabilities"/>), so it must not be larger than the broker's setting. At most
    /// 512 MiB, the largest the broker allows.
    /// </summary>
    public long MaxMessageSize { get; init; } = 16 * 1024 * 1024;

    /// <summary>
    /// The RabbitMQ management API, for example "http://guest:guest@localhost:15672", used by
    /// <see cref="IMessageAdmin.GetStatsAsync"/> to count delivered messages that are not settled yet (including the
    /// ones a receiver has prefetched and not handed to a handler; queued and dead-lettered messages are always counted
    /// with passive declares, which do not lag), and,
    /// with <see cref="DelayedDelivery"/>, to warn about what holds up delayed delivery: queues whose policy makes them
    /// refuse messages when full, policies that change the delay levels, the landing queues (one per target of delayed
    /// messages, which delivers them) or the discard queue, and delay levels and landing queues whose expired messages
    /// wait for their next hop for a minute or more. Credentials in the URI are used for basic authentication; without
    /// them, those of <see cref="ConnectionString"/> are. Without an endpoint, in-flight messages are not counted and
    /// none of this is checked.
    /// </summary>
    public Uri? ManagementEndpoint { get; init; }

    /// <summary>
    /// Adjusts the connection factory the transport creates its connections with, after its defaults are applied (TLS,
    /// heartbeats, timeouts). Automatic recovery stays off: a receiver whose channel closes is replaced by Foundatio,
    /// and the transport opens a new connection when it next needs one.
    /// </summary>
    public Action<ConnectionFactory>? ConfigureConnectionFactory { get; init; }

    /// <summary>
    /// How long a send, publish, abandon or dead-letter waits for the broker to confirm its messages, including
    /// connecting and declaring what they go to, before it fails with <see cref="MessageBusException"/>; the messages
    /// may or may not have been delivered. A node cut off from its cluster can take publishes and never confirm them, so
    /// without a bound a send waits for as long as its caller's token. After a timeout the transport drops its
    /// publishing connection, when it opened it, so the next send connects again, possibly to another of
    /// <see cref="Hosts"/>. 30 seconds by default; <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> waits for the
    /// caller's token alone.
    /// </summary>
    public TimeSpan PublishTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one of this transport's consumers may hold a delivery without settling it before RabbitMQ takes it back,
    /// sent as the <c>x-consumer-timeout</c> argument of every consumer. Null (the default) leaves the broker's
    /// <c>consumer_timeout</c> in effect, 30 minutes unless changed. Set it above the longest a handler in this process
    /// runs. The broker times a delivery from when it sends it to the consumer, buffered or not, so with this set the
    /// receiver doesn't buffer deliveries behind its handler slots, beyond what fast handlers get through in about a
    /// second. When it passes, the broker cancels the consumer and returns every delivery the consumer hasn't settled,
    /// not just the late one: Foundatio cancels the handlers still running them, replaces the receiver, and handles
    /// all of them again.
    /// </summary>
    /// <remarks>
    /// Needs RabbitMQ 4.3 or later, where the timeout applies to quorum queues, which every durable source is. Older
    /// brokers ignore the argument, and the transport logs a warning: there, set a <c>consumer-timeout</c> policy on the
    /// queues instead (RabbitMQ 3.12 or later), above twice the longest handler run, since without this option the
    /// receiver buffers as many deliveries as it has handler slots, for example
    /// <c>rabbitmqctl set_policy long-handlers "^myapp\.queue\.exports\." '{"consumer-timeout":14400000}' --apply-to quorum_queues</c>.
    /// The transport does not set it as a queue argument, because RabbitMQ 4.3 refuses to declare a queue again without
    /// the same value and older brokers keep the first declaration's, so every process that sends to the queue would
    /// have to agree on it. Instance subscriptions, which are classic queues, have no timeout on RabbitMQ 4.3.
    /// </remarks>
    public TimeSpan? ConsumerTimeout { get; init; }

    /// <summary>Used to turn delivery times into delays. Delay queues expire messages on the broker's clock.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Receives the transport's logs.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>How long after a failed abandon or dead-letter the delivery is released back to its queue.</summary>
    internal TimeSpan ReleaseDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How many times a receiver replaces a consumer whose prefetch is used up by unsettled deliveries before it waits for settlements.</summary>
    internal int MaxRetiredConsumers { get; init; } = 64;

    /// <summary>How often, at most, <see cref="IMessageAdmin.GetStatsAsync"/> has the delay levels, landing queues and discard queue inspected through the management API.</summary>
    internal TimeSpan DelayCheckInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long the dead-letter worker of a delay level or landing queue must have no room for more expired messages before the transport warns that it is held up.</summary>
    internal TimeSpan DelayStallWarningAfter { get; init; } = TimeSpan.FromMinutes(1);
}
