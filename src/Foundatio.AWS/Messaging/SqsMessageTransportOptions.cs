using System;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging.Transport;

/// <summary>Settings for <see cref="SqsMessageTransport"/>.</summary>
public sealed record SqsMessageTransportOptions
{
    /// <summary>
    /// Used by <see cref="SqsMessageTransport(SqsMessageTransportOptions)"/> to create the SQS and SNS clients, for example
    /// "AccessKey=xxx;SecretKey=xxx;Region=us-east-1" or "ServiceUrl=http://localhost:4566;AccessKey=xxx;SecretKey=xxx".
    /// When empty, the default AWS credential and region resolution is used.
    /// </summary>
    public string? ConnectionString { get; init; }

    /// <summary>
    /// Prepended to every queue and topic name, so several environments can share an AWS account. A prefix of at most
    /// 32 letters, digits, '_' and '-' is used as it is; any other is shortened to 32 such characters ending in a hash
    /// of it (keeping a trailing separator), as names are.
    /// </summary>
    public string Prefix { get; init; } = String.Empty;

    /// <summary>
    /// Makes the transport throw <see cref="ArgumentException"/> instead of hashing a name that SQS or SNS would not
    /// take, so every physical name is the one you would guess: the prefix and the name for a queue or topic,
    /// <c>{prefix}{topic}-{subscription}</c> for a durable subscription's queue, and those followed by <c>-dlq</c> for
    /// dead-letter queues, with <c>.fifo</c> on FIFO ones. Names may then only use letters, digits, '_' and '-', within
    /// 80 characters for queues; pick them so that no two join to the same queue name (<c>a-b</c> + <c>c</c> and
    /// <c>a</c> + <c>b-c</c> do), which the transport cannot detect. Instance subscription queues are made up per
    /// receiver and still hashed. Changing it moves hashed names to new queues. Defaults to false.
    /// </summary>
    public bool StrictNames { get; init; }

    /// <summary>
    /// Makes every queue, topic and subscription an SQS FIFO queue or SNS FIFO topic (names end in ".fifo"), so
    /// messages with the same <see cref="OutgoingMessage.GroupKey"/> are delivered in order and a repeated
    /// <see cref="OutgoingMessage.DeduplicationId"/> is dropped within SQS's 5-minute window.
    /// </summary>
    /// <remarks>
    /// A message without a group key is its own group, so ungrouped messages are not ordered or held behind each
    /// other. A message without a deduplication id is never deduplicated. FIFO queues cannot delay single messages,
    /// so a delayed message is hidden when it is first received and holds back the later messages of its group until
    /// it is due; each time it is hidden adds one to the delivery count of every message waiting behind it, so they
    /// start with fewer retries. Dead letters are not ordered: each is its own group, so all of a group's dead letters can be
    /// inspected and replayed together. FIFO queues and topics have lower throughput limits than standard ones, and
    /// an SNS FIFO topic allows fewer subscriptions, which includes instance subscriptions. A transport with this
    /// option does not use the queues and topics of one without it.
    /// </remarks>
    public bool Fifo { get; init; }

    /// <summary>
    /// Makes the queues and topics it returns true for FIFO, as <see cref="Fifo"/> makes all of them, and leaves the
    /// others standard. It is asked with <see cref="MessageDestination.Queue"/> for a queue and
    /// <see cref="MessageDestination.Topic"/> for a topic, whose subscriptions follow it: SNS FIFO topics deliver only
    /// to FIFO queues. Ignored with <see cref="Fifo"/>. It must give the same answer in every process, and changing it
    /// for a queue or topic moves it to a new SQS queue or SNS topic (with or without ".fifo"), leaving the old one's
    /// messages behind. <see cref="SqsMessageTransport.GetCapabilities"/> answers per destination, so group keys and
    /// deduplication ids are honoured, and only warned about, where they apply.
    /// </summary>
    /// <example><c>FifoWhere = destination => destination.Name.StartsWith("ledger.", StringComparison.Ordinal)</c></example>
    public Func<MessageDestination, bool>? FifoWhere { get; init; }

    /// <summary>
    /// The SQS redrive policy's <c>maxReceiveCount</c>: after SQS has handed a message out this many times without it
    /// being settled, SQS moves it to its source's dead-letter queue itself. A backstop for a message whose handler
    /// crashes the process (out of memory, a stack overflow, a native crash) before Foundatio can dead-letter it,
    /// which would otherwise be received and crash a process forever. Set on the queues of queues and durable
    /// subscriptions when the transport first uses them, including queues created before; null leaves their redrive
    /// policies as they are. At most 1,000. Defaults to 100.
    /// </summary>
    /// <remarks>
    /// Keep it above the largest <c>MaxAttempts</c> of the source's handlers plus 10, where Foundatio dead-letters a
    /// message it keeps receiving without settling it, with its reason and <c>IDeadLetterHandler</c>; lower, and SQS
    /// moves such a message itself, without either. Dead-letter receivers report a reason saying SQS moved it. It also
    /// catches a crash Foundatio cannot see, such as one while reading the message. Leave more room where messages
    /// wait long: SQS counts every receive, including the hides of a long delay (one per 11 hours, about 30 for 13
    /// days) and, on FIFO queues, the hides of an earlier message of the group.
    /// </remarks>
    public int? MaxReceiveCount { get; init; } = DefaultMaxReceiveCount;

    /// <summary>The default <see cref="MaxReceiveCount"/>.</summary>
    public const int DefaultMaxReceiveCount = 100;

    /// <summary>
    /// How long an instance subscription queue survives without a heartbeat. Its receiver tags the queue every third
    /// of this time; once the heartbeat is older than this (the process stopped), the next instance receiver for the
    /// topic unsubscribes and deletes the queue.
    /// </summary>
    public TimeSpan InstanceSubscriptionTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Used to turn <see cref="OutgoingMessage.DeliverAt"/> into a delay. Instance heartbeats keep real time whatever this
    /// is, because other processes compare them.
    /// </summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Receives the transport's logs. Null for no logging.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Prints the options for <see cref="ToString"/> with the secret key in <see cref="ConnectionString"/> masked.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(nameof(ConnectionString)).Append(" = ").Append(RedactSecrets(ConnectionString))
            .Append(", ").Append(nameof(Prefix)).Append(" = ").Append(Prefix)
            .Append(", ").Append(nameof(StrictNames)).Append(" = ").Append(StrictNames)
            .Append(", ").Append(nameof(Fifo)).Append(" = ").Append(Fifo)
            .Append(", ").Append(nameof(FifoWhere)).Append(" = ").Append(FifoWhere)
            .Append(", ").Append(nameof(MaxReceiveCount)).Append(" = ").Append(MaxReceiveCount)
            .Append(", ").Append(nameof(InstanceSubscriptionTimeout)).Append(" = ").Append(InstanceSubscriptionTimeout)
            .Append(", ").Append(nameof(TimeProvider)).Append(" = ").Append(TimeProvider)
            .Append(", ").Append(nameof(LoggerFactory)).Append(" = ").Append(LoggerFactory);
        return true;
    }

    private static string? RedactSecrets(string? connectionString)
    {
        if (String.IsNullOrEmpty(connectionString))
            return connectionString;

        return String.Join(';', connectionString.Split(';').Select(option =>
        {
            int separator = option.IndexOf('=');
            return separator > 0 && IsSecret(option[..separator]) ? option[..(separator + 1)] + "***" : option;
        }));
    }

    /// <summary>The names <see cref="AmazonConnectionStringBuilder"/> accepts for the secret key, ignoring case and spaces.</summary>
    private static bool IsSecret(string name) => name.Replace(" ", String.Empty) is var key
        && (key.Equals("SecretKey", StringComparison.OrdinalIgnoreCase) || key.Equals("SecretAccessKey", StringComparison.OrdinalIgnoreCase) || key.Equals("Secret", StringComparison.OrdinalIgnoreCase));
}
