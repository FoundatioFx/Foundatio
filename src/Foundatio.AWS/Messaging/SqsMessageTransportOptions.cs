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
    /// Prepended to every queue and topic name, so several environments can share an AWS account. Letters, digits,
    /// '_' and '-' only, at most 32 characters.
    /// </summary>
    public string Prefix { get; init; } = String.Empty;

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
            .Append(", ").Append(nameof(Fifo)).Append(" = ").Append(Fifo)
            .Append(", ").Append(nameof(FifoWhere)).Append(" = ").Append(FifoWhere)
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
