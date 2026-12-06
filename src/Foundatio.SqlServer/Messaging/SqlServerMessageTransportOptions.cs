using System;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging.Transport;

/// <summary>Settings for <see cref="SqlServerMessageTransport"/>.</summary>
public sealed record SqlServerMessageTransportOptions
{
    /// <summary>
    /// The SqlClient connection string, for <c>UseSqlServer(options)</c> and an options factory; ignored when a
    /// connection string is passed to <c>UseSqlServer</c> or the constructor.
    /// </summary>
    public string? ConnectionString { get; init; }

    /// <summary>
    /// The database schema the transport's tables (<c>messages</c>, <c>message_subscriptions</c> and
    /// <c>message_deduplication</c>) live in: letters, digits and underscores. Defaults to <c>foundatio</c>.
    /// </summary>
    public string Schema { get; init; } = "foundatio";

    /// <summary>
    /// True, the default, to create the schema and tables on first use when they don't exist. Set it to false
    /// when your migrations create them from <see cref="SqlServerMessageTransport.GetSchemaScript"/>.
    /// </summary>
    public bool CreateSchema { get; init; } = true;

    /// <summary>
    /// The largest message accepted, measured by <see cref="MessageSize.Of(OutgoingMessage)"/>; larger ones are rejected
    /// with <see cref="MessageTooLargeException"/>. Defaults to 16 MiB, at most 1 GiB. Messages are rows, so large ones
    /// cost the database's log and buffer pool; store large payloads elsewhere and send a reference.
    /// </summary>
    public long MaxMessageSize { get; init; } = 16 * 1024 * 1024;

    /// <summary>How long a <see cref="OutgoingMessage.DeduplicationId"/> is remembered per destination. At least 1 millisecond.</summary>
    public TimeSpan DeduplicationWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long an instance subscription survives without a heartbeat. Its receiver renews it every third of this time;
    /// once it lapses (the process stopped), it gets no more copies and any transport removes it with its messages. At
    /// least a second.
    /// </summary>
    public TimeSpan InstanceSubscriptionTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The first wait between polls of an empty source. Waits double up to <see cref="MaxPollInterval"/>, and a received
    /// message resets them. Sends, publishes and releases through this transport wake its own waiting receivers at once.
    /// </summary>
    public TimeSpan MinPollInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// The longest wait between polls of an empty source, and so about the longest a message another process sends
    /// waits before it is received when <see cref="WatchForNewMessages"/> is off or misses it. Each idle receiver runs one indexed query per interval. Defaults to a second.
    /// </summary>
    public TimeSpan MaxPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// True, the default, so a waiting receiver gets a message another process sends within about 10 ms rather than at
    /// its next poll. Each process then keeps one connection per transport running a query, up to 30 seconds at a time,
    /// that reads the end of the messages table every few milliseconds, only while a receiver waits; it reads only rows
    /// other transactions don't hold. Delayed messages coming due and retries are still found by polls. Set it to false
    /// to rely on polling.
    /// </summary>
    public bool WatchForNewMessages { get; init; } = true;

    /// <summary>Turns <see cref="OutgoingMessage.DeliverAt"/> into a delay; delays are then timed by the database's clock.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Receives the transport's logs. Null for no logging.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}
