using System;
using System.Security.Cryptography;
using System.Text;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// Maps Foundatio names to SQS queue and SNS topic names. SQS and SNS allow letters, digits, '_' and '-' (80 and 256
/// characters, including the ".fifo" suffix of FIFO queues and topics); Foundatio names may also contain '.' and have
/// no length limit. A name that is already legal is used as-is. Any other name, and every derived name (subscription,
/// dead-letter and instance queues), is sanitized, shortened and suffixed with a hash of the exact Foundatio name, so
/// distinct names never map to the same queue. So is a prefix that is not legal or longer than 32 characters. With
/// strict names, nothing but instance queues is hashed: a name that does not fit throws, and derived names are the
/// joined names, which the app must keep from colliding.
/// </summary>
internal sealed class SqsMessageTransportNames
{
    public const int MaxNamePrefixLength = 32;
    public const string FifoSuffix = ".fifo";
    private const int MaxQueueNameLength = 80;
    private const int MaxTopicNameLength = 256;
    private const int MaxFifoIdLength = 128;
    private const int HashLength = 12;
    private const int FifoIdHashLength = 32;
    private const int InstanceTopicLength = 48;
    private const int InstanceHintLength = 14;
    private const int InstanceIdLength = 12;

    private readonly string _prefix;
    private readonly bool _allFifo;
    private readonly Func<MessageDestination, bool>? _fifoWhere;
    private readonly bool _strict;

    public SqsMessageTransportNames(string prefix, bool fifo, Func<MessageDestination, bool>? fifoWhere = null, bool strict = false)
    {
        _prefix = FitPrefix(prefix, strict);
        _allFifo = fifo;
        _fifoWhere = fifo ? null : fifoWhere;
        _strict = strict;
    }

    /// <summary>The prefix the names start with: the configured one, or, when that does not fit, its hashed form.</summary>
    public string Prefix => _prefix;

    /// <summary>Whether the queue is a FIFO queue.</summary>
    public bool IsFifoQueue(string name) => _allFifo || _fifoWhere?.Invoke(MessageDestination.Queue(name)) == true;

    /// <summary>Whether the topic is a FIFO topic, and so its subscription and instance queues FIFO queues.</summary>
    public bool IsFifoTopic(string topic) => _allFifo || _fifoWhere?.Invoke(MessageDestination.Topic(topic)) == true;

    /// <summary>Whether what the destination sends to is FIFO: the queue, or the topic of a topic or subscription.</summary>
    public bool IsFifo(MessageDestination destination) =>
        destination.Kind == MessageDestinationKind.Queue ? IsFifoQueue(destination.Name) : IsFifoTopic(destination.TopicName!);

    /// <summary>Whether the source's queue is FIFO: a queue's own choice, or its topic's for a subscription.</summary>
    public bool IsFifo(MessageSource source) => source.Kind switch
    {
        MessageSourceKind.Queue => IsFifoQueue(source.Name),
        MessageSourceKind.DeadLetter => IsFifo(source.DeadLetterOf!),
        _ => IsFifoTopic(source.Topic!)
    };

    /// <summary>SQS and SNS require the names of FIFO queues and topics, and only theirs, to end in ".fifo".</summary>
    public static bool IsFifoName(string nameOrUrl) => nameOrUrl.EndsWith(FifoSuffix, StringComparison.Ordinal);

    public string Queue(string name) =>
        Fit(_prefix + name, $"queue:{name}", MaxQueueNameLength, alwaysHash: false, IsFifoQueue(name));

    public string Topic(string name) =>
        Fit(_prefix + name, $"topic:{name}", MaxTopicNameLength, alwaysHash: false, IsFifoTopic(name));

    public string Subscription(string topic, string name) =>
        Fit($"{_prefix}{topic}-{name}", $"subscription:{topic}/{name}", MaxQueueNameLength, alwaysHash: true, IsFifoTopic(topic));

    public string DeadLetter(MessageSource source) => source.Kind switch
    {
        MessageSourceKind.Queue => Fit($"{_prefix}{source.Name}-dlq", $"deadletter:queue:{source.Name}", MaxQueueNameLength, alwaysHash: true, IsFifoQueue(source.Name)),
        MessageSourceKind.Subscription => Fit($"{_prefix}{source.Topic}-{source.Name}-dlq", $"deadletter:subscription:{source.Topic}/{source.Name}", MaxQueueNameLength, alwaysHash: true, IsFifoTopic(source.Topic!)),
        MessageSourceKind.DeadLetter => DeadLetter(source.DeadLetterOf!),
        _ => throw new ArgumentException($"{source.Kind} sources do not have a dead-letter queue.", nameof(source))
    };

    /// <summary>The name every instance queue of a topic starts with, so a sweep can list them by prefix.</summary>
    public string InstancePrefix(string topic) =>
        FitInstancePrefix(_prefix + topic, $"instance:{topic}");

    /// <summary>A unique instance queue name; the hint is shortened to leave room for the ".fifo" suffix.</summary>
    public static string NewInstance(string instancePrefix, string hint, bool fifo)
    {
        string suffix = fifo ? FifoSuffix : String.Empty;
        string sanitizedHint = Sanitize(hint);
        int hintLength = InstanceHintLength - suffix.Length;
        if (sanitizedHint.Length > hintLength)
            sanitizedHint = sanitizedHint[..hintLength];

        string id = Guid.NewGuid().ToString("N")[..InstanceIdLength];
        return (sanitizedHint.Length > 0 ? $"{instancePrefix}{sanitizedHint}-{id}" : instancePrefix + id) + suffix;
    }

    /// <summary>
    /// A FIFO message group or deduplication id: 1 to 128 printable ASCII characters other than space. Any other value
    /// is sanitized, shortened and suffixed with a hash of the exact value.
    /// </summary>
    public static string FifoId(string value)
    {
        if (value.Length is > 0 and <= MaxFifoIdLength && IsFifoIdLegal(value))
            return value;

        var builder = new StringBuilder(MaxFifoIdLength);
        foreach (char c in value)
        {
            if (builder.Length == MaxFifoIdLength - FifoIdHashLength - 1)
                break;

            builder.Append(c is > ' ' and <= '~' ? c : '_');
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
        return builder.Append('-').Append(Convert.ToHexString(hash[..(FifoIdHashLength / 2)]).ToLowerInvariant()).ToString();
    }

    /// <summary>
    /// A prefix of at most 32 letters, digits, '_' and '-' as it is; any other sanitized, shortened and suffixed with a
    /// hash of the exact prefix, keeping a trailing separator, or with strict names, an exception.
    /// </summary>
    public static string FitPrefix(string prefix, bool strict)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Length <= MaxNamePrefixLength && IsLegal(prefix))
            return prefix;

        if (strict)
            throw new ArgumentException($"The name prefix \"{prefix}\" must be at most {MaxNamePrefixLength} letters, digits, '_' or '-' with StrictNames, which does not hash it.", nameof(prefix));

        string separator = prefix.Length > 0 && prefix[^1] is '-' or '_' or '.' ? (prefix[^1] == '_' ? "_" : "-") : String.Empty;
        string trimmed = prefix.Length > 0 && separator.Length > 0 ? prefix[..^1] : prefix;
        string sanitized = Sanitize(trimmed);
        int readableLength = MaxNamePrefixLength - HashLength - 1 - separator.Length;
        if (sanitized.Length > readableLength)
            sanitized = sanitized[..readableLength];

        return $"{sanitized}-{Hash(prefix)}{separator}";
    }

    /// <summary>Instance queues are made up per receiver, so they are hashed even with strict names.</summary>
    private string FitInstancePrefix(string readable, string key)
    {
        string sanitized = Sanitize(readable);
        int readableLength = InstanceTopicLength - HashLength - 1;
        if (sanitized.Length > readableLength)
            sanitized = sanitized[..readableLength];

        return $"{sanitized}-{Hash(_prefix + "|" + key)}-i-";
    }

    private string Fit(string readable, string key, int maxLength, bool alwaysHash, bool fifo) => fifo
        ? FitWithoutSuffix(readable, key, maxLength - FifoSuffix.Length, alwaysHash) + FifoSuffix
        : FitWithoutSuffix(readable, key, maxLength, alwaysHash);

    private string FitWithoutSuffix(string readable, string key, int maxLength, bool alwaysHash)
    {
        if (_strict)
        {
            if (readable.Length > maxLength || !IsLegal(readable))
            {
                throw new ArgumentException($"\"{readable}\", the SQS or SNS name of {key}, must be at most {maxLength} letters, digits, '_' or '-' with StrictNames, " +
                    "which does not hash names. Rename it, shorten the prefix, or turn StrictNames off.", nameof(key));
            }

            return readable;
        }

        if (!alwaysHash && readable.Length <= maxLength && IsLegal(readable))
            return readable;

        string sanitized = Sanitize(readable);
        int readableLength = maxLength - HashLength - 1;
        if (sanitized.Length > readableLength)
            sanitized = sanitized[..readableLength];

        return $"{sanitized}-{Hash(_prefix + "|" + key)}";
    }

    private static string Hash(string value)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
        return Convert.ToHexString(hash[..(HashLength / 2)]).ToLowerInvariant();
    }

    private static string Sanitize(string value)
    {
        return String.Create(value.Length, value, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
                span[i] = IsLegal(source[i]) ? source[i] : '_';
        });
    }

    private static bool IsLegal(string value)
    {
        foreach (char c in value)
        {
            if (!IsLegal(c))
                return false;
        }

        return true;
    }

    private static bool IsFifoIdLegal(string value)
    {
        foreach (char c in value)
        {
            if (c is <= ' ' or > '~')
                return false;
        }

        return true;
    }

    private static bool IsLegal(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-';
}
