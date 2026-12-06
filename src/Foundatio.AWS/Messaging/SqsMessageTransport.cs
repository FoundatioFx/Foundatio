using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Credentials;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Foundatio.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SnsNotFoundException = Amazon.SimpleNotificationService.Model.NotFoundException;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// A message transport on Amazon SQS and SNS. A queue is an SQS queue; a topic is an SNS topic; a durable subscription
/// is an SQS queue subscribed to the topic with raw message delivery; an instance subscription is a per-receiver SQS
/// queue that is unsubscribed and deleted when the receiver is disposed, or by a later receiver once its heartbeat
/// tag goes stale. Every source has its own dead-letter queue. Queues the transport creates keep messages for 14 days.
/// Leases are visibility timeouts. Queues, topics, subscriptions and queue policies are created on first use. With
/// <see cref="SqsMessageTransportOptions.Fifo"/>, all of them are FIFO and group keys are ordered; with
/// <see cref="SqsMessageTransportOptions.FifoWhere"/>, the queues and topics it picks are, and a FIFO topic's
/// subscriptions. On a standard queue, a group key sent to a queue or subscription is also its SQS message group id,
/// which SQS fair queues use to keep one busy group from delaying the others; SNS standard topics do not take a group id.
/// </summary>
/// <remarks>
/// <para>
/// SNS cannot delay a publish, FIFO queues cannot delay a single message, and standard queues delay a send by at most
/// 15 minutes. So such a message carries its delivery time and is hidden with a visibility timeout when it is first
/// received (on a standard queue, once the 15 minutes SQS can delay it have passed), again every 11 hours, until it is
/// due: a receive and a visibility change every 11 hours, for delays of up to 13 days. Hidden messages count toward
/// SQS's quota of messages in flight per queue (about 120,000), past which SQS returns no message of the queue at all.
/// So on a standard queue that already has 50,000 in flight, an early message is instead sent again with a delay of up
/// to 15 minutes, which does not count toward the quota but costs a send, a receive and a delete every 15 minutes.
/// Receivers read the queue's count again after every 1,000 hides, so many hiding a burst together stay near the
/// 50,000; one that SQS refuses with <c>OverLimit</c> sends early messages again for a minute and releases the last
/// 1,000 it hid. FIFO queues can only hide, so a burst of long-delayed messages can stall one; use jobs for long or
/// high-volume delays.
/// </para>
/// <para>
/// On FIFO queues a hidden message holds back the later messages of its group. SQS returns those in the same receive
/// and counts it, so each hide adds one to the delivery count, and so the attempt number, of each message waiting
/// behind it: a group's messages queued behind one delayed by days start with fewer retries, or none.
/// </para>
/// <para>
/// Subscription and instance queues are created with the policy that lets their topic send to them, so SNS may deliver
/// as soon as the subscription exists. AWS applies a policy changed on an existing queue within about a minute, and
/// SNS drops a message it is not allowed to deliver, so messages published in that time to a subscription whose queue
/// existed without the permission (for example one re-created after <see cref="IMessageAdmin.DeleteAsync"/>) can be lost.
/// </para>
/// <para>
/// Deleting a source keeps its queue, because SQS does not let a deleted queue's name be reused for 60 seconds and
/// purges are asynchronous. The subscription is removed from its topic, the visible messages are deleted, and the
/// queue is tagged with the queue's own time of the deletion so receivers discard messages that were in flight or
/// delayed and become visible later. A receiver still open on a deleted subscription notices within seconds of
/// receiving nothing that its queue lost the topic's permission, and throws <see cref="MessageReceiverFaultedException"/>,
/// so its replacement subscribes the queue again.
/// </para>
/// </remarks>
public sealed class SqsMessageTransport : IMessageTransport
{
    internal const int MaxBatchSize = 10;
    internal const int MaxVisibilityTimeoutSeconds = 12 * 60 * 60;
    internal const string HeartbeatTag = "foundatio-heartbeat";
    internal const string TopicTag = "foundatio-topic";
    internal const string PurgedBeforeTag = "foundatio-purged-before";
    internal const string SentTimestampAttribute = "SentTimestamp";
    internal const string ReceiveCountAttribute = "ApproximateReceiveCount";
    internal const string FirstReceiveTimestampAttribute = "ApproximateFirstReceiveTimestamp";
    private const int MaxSendAttempts = 3;

    /// <summary>
    /// How many batch calls to one queue or topic a single send may start before it waits to share the next one. Two
    /// keeps closed-loop senders as fast as one call per send while sending about a quarter as many requests.
    /// </summary>
    private const int SendCallsBeforeBatching = 2;
    private const int MaxNewQueueAttempts = 5;
    private const int MaxInstanceChecksPerSweep = 20;
    private const int MaxSubscriptionPagesPerSweep = 10;
    private const int MaxSubscriptionPagesPerDelete = 100;
    private const int SweepIntervalInTimeouts = 6;

    /// <summary>
    /// How many receives Foundatio may run at once on one receiver. A receive returns at most 10 messages per round
    /// trip, so concurrent receives keep handlers busy; SQS never hands one message, or one FIFO group, to two of them.
    /// Reading ahead, Foundatio parks all but one while the queue is drained.
    /// </summary>
    private const int MaxReceivesInFlight = 16;

    private static readonly TimeSpan MaxNativeDelay = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MessageRetention = TimeSpan.FromDays(14);
    private static readonly TimeSpan NewQueueRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>Hidden messages are kept until due, but a day short of the retention period, so they can still be retried.</summary>
    private static readonly TimeSpan MaxEmulatedDelay = MessageRetention - TimeSpan.FromDays(1);

    private readonly bool _ownsClients;
    private readonly SqsMessageTransportNames _names;
    private readonly Dictionary<string, string> _queueAttributes;
    private readonly TransportCapabilities _queueCapabilities;
    private readonly TransportCapabilities _fifoCapabilities;
    private readonly TransportCapabilities _fifoQueueCapabilities;
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _queueUrls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _topicArns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SettlementBatcher<SqsEncodedMessage>> _queueSends = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SettlementBatcher<SqsEncodedMessage>> _topicSends = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _lastSweeps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<SqsMessageReceiver, byte> _receivers = new();
    private readonly ConcurrentDictionary<MessageSource, byte> _loggedSources = new();
    private int _disposed;

    /// <summary>Creates the SQS and SNS clients from <see cref="SqsMessageTransportOptions.ConnectionString"/> and disposes them with the transport.</summary>
    public SqsMessageTransport(SqsMessageTransportOptions options)
        : this(CreateSqsClient(options), CreateSnsClient(options), options, ownsClients: true)
    {
    }

    /// <summary>Uses the given clients, which the caller owns.</summary>
    public SqsMessageTransport(IAmazonSQS sqs, IAmazonSimpleNotificationService sns, SqsMessageTransportOptions? options = null)
        : this(sqs, sns, options, ownsClients: false)
    {
    }

    private SqsMessageTransport(IAmazonSQS sqs, IAmazonSimpleNotificationService sns, SqsMessageTransportOptions? options, bool ownsClients)
    {
        ArgumentNullException.ThrowIfNull(sqs);
        ArgumentNullException.ThrowIfNull(sns);
        Options = options ?? new SqsMessageTransportOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.InstanceSubscriptionTimeout, TimeSpan.FromSeconds(1), nameof(options));
        if (Options.MaxReceiveCount is { } maxReceiveCount)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxReceiveCount, 1, nameof(options));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(maxReceiveCount, 1000, nameof(options));
        }

        Sqs = sqs;
        Sns = sns;
        _ownsClients = ownsClients;
        _names = new SqsMessageTransportNames(Options.Prefix, Options.Fifo, Options.FifoWhere, Options.StrictNames);
        _queueAttributes = new Dictionary<string, string>
        {
            [QueueAttributeName.MessageRetentionPeriod] = ((int)MessageRetention.TotalSeconds).ToString(CultureInfo.InvariantCulture),
            [QueueAttributeName.MaximumMessageSize] = SqsMessageTransportCodec.MaxQueueBrokerMessageSize.ToString(CultureInfo.InvariantCulture)
        };

        TimeProvider = Options.TimeProvider ?? TimeProvider.System;
        Logger = (Options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger<SqsMessageTransport>();
        Capabilities = CreateCapabilities(Options.Fifo, SqsMessageTransportCodec.MaxMessageSize);
        _queueCapabilities = Capabilities with { MaxMessageSize = SqsMessageTransportCodec.MaxQueueMessageSize };
        _fifoCapabilities = CreateCapabilities(fifo: true, SqsMessageTransportCodec.MaxMessageSize);
        _fifoQueueCapabilities = _fifoCapabilities with { MaxMessageSize = SqsMessageTransportCodec.MaxQueueMessageSize };
    }

    /// <summary>
    /// What every destination supports; <see cref="GetCapabilities"/> answers for each one. Sends and publishes can be
    /// delayed by up to 13 days. Standard queues delay a send natively for up to 15 minutes; the rest of a longer send's
    /// delay, every delay on FIFO queues, and every publish are applied by hiding the message once received, again every
    /// 11 hours, until it is due; on FIFO queues that holds back the later messages of its group. Retries are delayed
    /// with a visibility timeout of up to 12 hours from the receive. Messages may be 252 KiB as <see cref="MessageSize"/>
    /// measures them, 1,020 KiB when sent to a queue: SNS accepts 256 KiB and SQS 1 MiB including the transport's
    /// envelope, which keeps 4 KiB for framing and the dead-letter reason. A receiver takes up to 16 concurrent receives
    /// of up to 10 messages each. FIFO queues and topics order groups (dead letters excepted) and deduplicate within 5 minutes.
    /// </summary>
    public TransportCapabilities Capabilities { get; }

    /// <summary>
    /// The capabilities of <see cref="Capabilities"/>, with <see cref="TransportCapabilities.OrderedGroups"/> and
    /// <see cref="TransportCapabilities.Deduplication"/> for a destination that is FIFO: every one with
    /// <see cref="SqsMessageTransportOptions.Fifo"/>, or those <see cref="SqsMessageTransportOptions.FifoWhere"/> picks.
    /// Sends to a queue or one subscription may be 1,020 KiB as <see cref="MessageSize"/> measures them, since SQS takes
    /// 1 MiB; publishes stay at 252 KiB, as SNS takes 256 KiB.
    /// </summary>
    public TransportCapabilities GetCapabilities(MessageDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        bool topic = destination.Kind == MessageDestinationKind.Topic;
        return _names.IsFifo(destination)
            ? topic ? _fifoCapabilities : _fifoQueueCapabilities
            : topic ? Capabilities : _queueCapabilities;
    }

    internal SqsMessageTransportOptions Options { get; }

    /// <summary>
    /// How long after a receiver's delete or visibility-change call on a standard queue the next one that is not full
    /// waits, gathering the settlements that arrive meanwhile: under a steady stream of completions SQS gets fewer,
    /// fuller batch calls, while a lone completion still goes at once. Zero on FIFO queues, where SQS holds a group's
    /// next message until the one before it is deleted. Settable for tests.
    /// </summary>
    internal TimeSpan SettlementInterval { get; set; } = TimeSpan.FromMilliseconds(20);
    internal IAmazonSQS Sqs { get; }
    internal IAmazonSimpleNotificationService Sns { get; }
    internal TimeProvider TimeProvider { get; }
    internal ILogger Logger { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    /// <inheritdoc />
    /// <remarks>Creates the subscription's queue and its SNS subscription.</remarks>
    async Task IMessageTransport.EnsureSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (subscription.Kind != MessageSourceKind.Subscription)
            throw new ArgumentException($"Only a durable subscription can be created ahead of its receiver, not {subscription}.", nameof(subscription));
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await SubscribeAsync(subscription, _names.Subscription(subscription.Topic!, subscription.Name), cancellationToken).AnyContext();
        }
        catch (AmazonServiceException ex)
        {
            throw new MessageBusException($"Could not create {subscription}: {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    async Task IMessageTransport.SendAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(messages);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (messages.Count == 0)
            return;

        var now = TimeProvider.GetUtcNow();
        var encoded = messages.Select(m => Encode(destination, m, now)).ToList();
        try
        {
            switch (destination.Kind)
            {
                case MessageDestinationKind.Queue:
                    await SendToQueueAsync(_names.Queue(destination.Name), encoded, cancellationToken, _names.DeadLetter(MessageSource.Queue(destination.Name))).AnyContext();
                    break;
                case MessageDestinationKind.Subscription:
                    var subscription = MessageSource.Subscription(destination.TopicName!, destination.Name);
                    string queueName = _names.Subscription(destination.TopicName!, destination.Name);
                    await SubscribeAsync(subscription, queueName, cancellationToken).AnyContext();
                    await SendToQueueAsync(queueName, encoded, cancellationToken, _names.DeadLetter(subscription)).AnyContext();
                    break;
                default:
                    await PublishAsync(_names.Topic(destination.Name), encoded, cancellationToken).AnyContext();
                    break;
            }
        }
        catch (AmazonServiceException ex)
        {
            throw new MessageBusException($"Could not send to {destination}: {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    async Task<IMessageReceiver> IMessageTransport.CreateReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LeaseDuration, TimeSpan.Zero, nameof(options));
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        SqsMessageReceiver receiver;
        try
        {
            receiver = source.Kind switch
            {
                MessageSourceKind.InstanceSubscription => await CreateInstanceReceiverAsync(source, options, cancellationToken).AnyContext(),
                MessageSourceKind.Subscription => await CreateSubscriptionReceiverAsync(source, options, cancellationToken).AnyContext(),
                MessageSourceKind.DeadLetter => await CreateQueueReceiverAsync(source, options, _names.DeadLetter(source), cancellationToken).AnyContext(),
                _ => await CreateQueueReceiverAsync(source, options, _names.Queue(source.Name), cancellationToken).AnyContext()
            };
        }
        catch (AmazonServiceException ex)
        {
            throw new MessageBusException($"Could not open a receiver for {source}: {ex.Message}", ex);
        }

        _receivers.TryAdd(receiver, 0);
        receiver.Start();
        return receiver;
    }

    /// <summary>
    /// Reads the approximate counts SQS keeps for the source's queue and its dead-letter queue, with one
    /// GetQueueAttributes call each, and creates neither. SQS can take a minute to bring them up to date.
    /// <see cref="MessageSourceStats.InFlight"/> counts every message SQS hides: deliveries, retries waiting out their
    /// delay, and messages a receiver hid until a delivery time SQS could not apply (delayed publishes, delays on FIFO
    /// queues and delays past 15 minutes). <see cref="MessageSourceStats.Delayed"/> counts only the delays SQS applies,
    /// so it is null on FIFO queues, which apply none. <see cref="MessageSourceStats.DeadLettered"/> includes dead
    /// letters a receiver holds. Instance subscriptions are not counted (null): each receiver has its own queue.
    /// </summary>
    /// <exception cref="ArgumentException">The source is a dead-letter source.</exception>
    async Task<MessageSourceStats?> IMessageTransport.GetStatsAsync(MessageSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind == MessageSourceKind.DeadLetter)
            throw new ArgumentException("A dead-letter queue is counted as the DeadLettered count of the source it belongs to.", nameof(source));

        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Kind == MessageSourceKind.InstanceSubscription)
            return null;

        string queueName = source.Kind == MessageSourceKind.Subscription ? _names.Subscription(source.Topic!, source.Name) : _names.Queue(source.Name);
        try
        {
            var queue = GetQueueCountsAsync(queueName, cancellationToken);
            var deadLetters = GetQueueCountsAsync(_names.DeadLetter(source), cancellationToken);
            await Task.WhenAll(queue, deadLetters).AnyContext();

            var (queued, delayed, inFlight) = await queue.AnyContext();
            var (deadVisible, deadDelayed, deadInFlight) = await deadLetters.AnyContext();
            return new MessageSourceStats
            {
                Source = source,
                Queued = queued,
                Delayed = SqsMessageTransportNames.IsFifoName(queueName) ? null : delayed,
                InFlight = inFlight,
                DeadLettered = deadVisible + deadDelayed + deadInFlight
            };
        }
        catch (AmazonServiceException ex)
        {
            throw new MessageBusException($"Could not read the counts of {source}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The SQS queue, its dead-letter queue and, for a durable subscription, the SNS topic, as the transport names them,
    /// with their URLs and ARNs once they exist. Creates nothing: a GetQueueUrl and a GetQueueAttributes call per queue
    /// not yet used by this transport, and a topic ARN built from the queue's account and region.
    /// </summary>
    async Task<MessageSourceAddress?> IMessageTransport.GetAddressAsync(MessageSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThrowIfDisposed();
        if (source.Kind == MessageSourceKind.DeadLetter)
            source = source.DeadLetterOf!;
        if (source.Kind == MessageSourceKind.InstanceSubscription)
            return null;

        string queueName = source.Kind == MessageSourceKind.Subscription ? _names.Subscription(source.Topic!, source.Name) : _names.Queue(source.Name);
        try
        {
            var queue = GetQueueAddressAsync(queueName, cancellationToken);
            var deadLetterQueue = GetQueueAddressAsync(_names.DeadLetter(source), cancellationToken);
            await Task.WhenAll(queue, deadLetterQueue).AnyContext();

            BrokerEntityAddress? topic = null;
            if (source.Kind == MessageSourceKind.Subscription)
            {
                string topicName = _names.Topic(source.Topic!);
                string? topicArn = await GetCachedAsync(_topicArns, topicName).AnyContext()
                    ?? ((await queue.AnyContext()).ResourceId is { } queueArn ? GetTopicArn(queueArn, topicName) : null);
                topic = new BrokerEntityAddress(topicName) { ResourceId = topicArn };
            }

            return new MessageSourceAddress { Source = source, Queue = await queue.AnyContext(), DeadLetterQueue = await deadLetterQueue.AnyContext(), Topic = topic };
        }
        catch (AmazonServiceException ex)
        {
            throw new MessageBusException($"Could not read the address of {source}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Removes the messages and dead letters the source held when called, and unsubscribes a durable subscription from
    /// its topic, but keeps the queues, so the source can be used again at once. Messages sent during the call are kept;
    /// those it receives are hidden until it returns, which adds one to their delivery count. Messages that were in
    /// flight or delayed during the deletion are discarded by receivers opened afterwards, using the deletion time
    /// tagged on the queue. On FIFO queues, SQS keeps dropping deduplication ids seen in the 5 minutes before the deletion.
    /// </summary>
    async Task IMessageTransport.DeleteAsync(MessageSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThrowIfDisposed();
        if (source.Kind == MessageSourceKind.InstanceSubscription)
            throw new ArgumentException("Instance subscriptions are removed by disposing their receiver.", nameof(source));

        try
        {
            switch (source.Kind)
            {
                case MessageSourceKind.Queue:
                    await PurgeAsync(_names.Queue(source.Name), cancellationToken).AnyContext();
                    break;
                case MessageSourceKind.Subscription:
                    string queueName = _names.Subscription(source.Topic!, source.Name);
                    await UnsubscribeAsync(source.Topic!, queueName, cancellationToken).AnyContext();
                    await PurgeAsync(queueName, cancellationToken).AnyContext();
                    break;
            }

            await PurgeAsync(_names.DeadLetter(source), cancellationToken).AnyContext();
        }
        catch (AmazonServiceException ex)
        {
            throw new MessageBusException($"Could not delete {source}: {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        foreach (var receiver in _receivers.Keys)
            await receiver.DisposeAsync().AnyContext();

        if (_ownsClients)
        {
            Sqs.Dispose();
            Sns.Dispose();
        }
    }

    internal void Untrack(SqsMessageReceiver receiver) => _receivers.TryRemove(receiver, out _);

    internal static bool IsLeaseLost(AmazonServiceException ex) =>
        ex is ReceiptHandleIsInvalidException or MessageNotInflightException || IsLeaseLost(ex.ErrorCode);

    /// <summary>
    /// SQS reports a receipt handle that expired, was replaced by a newer delivery or belongs to a deleted message
    /// with one of these codes. <c>InvalidParameterValue</c> is what real SQS returns for an expired receipt handle.
    /// </summary>
    internal static bool IsLeaseLost(string? errorCode) => errorCode is "ReceiptHandleIsInvalid" or "MessageNotInflight"
        or "AWS.SimpleQueueService.MessageNotInflight" or "InvalidParameterValue" or "InvalidParameterValueException";

    internal static long? GetNumber(Dictionary<string, string>? attributes, string name) =>
        attributes?.GetValueOrDefault(name) is { } value && Int64.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) ? number : null;

    /// <summary>
    /// Copies a delivery to a dead-letter queue with the reason. Dead letters are not ordered, so on FIFO queues each
    /// is its own message group and a group's dead letters can be inspected together. The copy is deduplicated by the
    /// delivery, so a retried dead-lettering is not copied twice but a message dead-lettered again after a replay is.
    /// </summary>
    internal async Task SendDeadLetterAsync(string deadLetterQueueName, IncomingMessage message, string deliveryId, string reason, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(message.Headers, StringComparer.Ordinal)
        {
            [KnownHeaders.DeadLetterReason] = SqsMessageTransportCodec.TruncateUtf8(reason ?? String.Empty, SqsMessageTransportCodec.MaxDeadLetterReasonBytes)
        };

        var deadLetter = new OutgoingMessage { MessageId = message.MessageId, Body = message.Body, Headers = headers, GroupKey = message.GroupKey };
        var encoded = SqsMessageTransportCodec.Encode(deadLetter, null);
        if (SqsMessageTransportNames.IsFifoName(deadLetterQueueName))
        {
            string id = SqsMessageTransportNames.FifoId(deliveryId);
            encoded = encoded with { GroupId = id, DeduplicationId = id };
        }

        await SendToQueueAsync(deadLetterQueueName, [encoded], cancellationToken).AnyContext();
    }

    internal Task HeartbeatAsync(string queueUrl, CancellationToken cancellationToken) =>
        Sqs.TagQueueAsync(new TagQueueRequest { QueueUrl = queueUrl, Tags = new Dictionary<string, string> { [HeartbeatTag] = GetHeartbeat() } }, cancellationToken);

    internal async Task RemoveInstanceAsync(SqsInstanceSubscription instance)
    {
        await UnsubscribeAsync(instance.SubscriptionArn).AnyContext();
        await DeleteQueueAsync(instance.QueueUrl).AnyContext();
    }

    private static TransportCapabilities CreateCapabilities(bool fifo, int maxMessageSize) => new()
    {
        MaxDelay = MaxEmulatedDelay,
        MaxPublishDelay = MaxEmulatedDelay,
        MaxRetryDelay = TimeSpan.FromSeconds(MaxVisibilityTimeoutSeconds),
        MinRetryDelay = TimeSpan.FromSeconds(1), // visibility timeouts are whole seconds
        MaxSendBatchSize = MaxBatchSize,
        MaxReceiveBatchSize = MaxBatchSize,
        MaxConcurrentReceives = MaxReceivesInFlight,
        ReceiveAhead = true,
        MaxMessageSize = maxMessageSize,
        MaxLeaseDuration = TimeSpan.FromSeconds(MaxVisibilityTimeoutSeconds),
        LeaseExpiration = true,
        OrderedGroups = fifo,
        // Standard queues give a send's group key to SQS fair queues as its MessageGroupId (see Encode).
        FairGroups = !fifo,
        Deduplication = fifo
    };

    private SqsEncodedMessage Encode(MessageDestination destination, OutgoingMessage message, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(message, nameof(message));
        var (brokerLimit, limit) = SqsMessageTransportCodec.GetLimits(destination.Kind);
        long size = MessageSize.Of(message);
        if (size > limit)
        {
            throw new MessageTooLargeException($"Message {message.MessageId} is {size} bytes with its headers and ids, which exceeds the SQS transport limit of {limit} bytes for {destination}.")
            {
                Size = size,
                Limit = limit
            };
        }

        // Standard queues delay natively; a delay SQS cannot apply travels in the envelope and the receiver hides the
        // message until it is due.
        bool fifo = _names.IsFifo(destination);
        bool nativeDelay = destination.Kind != MessageDestinationKind.Topic && !fifo;
        var deliverAt = message.DeliverAt > now ? message.DeliverAt : null;
        var hideUntil = deliverAt is { } at && (!nativeDelay || at - now > MaxNativeDelay) ? deliverAt : null;
        var encoded = SqsMessageTransportCodec.Encode(message, hideUntil) with { DelaySeconds = nativeDelay ? GetDelaySeconds(deliverAt, now) : 0 };
        if (encoded.Size > brokerLimit)
        {
            throw new MessageTooLargeException($"Message {message.MessageId} is {encoded.Size} bytes once encoded, over the {brokerLimit} bytes {(destination.Kind == MessageDestinationKind.Topic ? "SNS" : "SQS")} accepts: its {message.Headers.Count} headers need more framing than the transport reserves.")
            {
                Size = encoded.Size,
                Limit = brokerLimit
            };
        }

        // On standard queues, SQS fair queues use the group id to keep a busy group from delaying the others. SNS standard
        // topics do not take one, so a publish keeps its group key only in the envelope.
        if (!fifo)
            return message.GroupKey is { } groupKey && destination.Kind != MessageDestinationKind.Topic ? encoded with { GroupId = SqsMessageTransportNames.FifoId(groupKey) } : encoded;

        // An ungrouped message is its own group, so it is not held behind others. Without a deduplication id, a random
        // one makes SQS drop only the retries of this very send.
        return encoded with
        {
            GroupId = SqsMessageTransportNames.FifoId(message.GroupKey ?? message.MessageId),
            DeduplicationId = message.DeduplicationId is { } deduplicationId ? SqsMessageTransportNames.FifoId(deduplicationId) : Guid.NewGuid().ToString("N")
        };
    }

    private async Task<SqsMessageReceiver> CreateQueueReceiverAsync(MessageSource source, ReceiverOptions options, string queueName, CancellationToken cancellationToken)
    {
        string? deadLetterQueueName = source.Kind == MessageSourceKind.DeadLetter ? null : _names.DeadLetter(source);
        string queueUrl = await GetQueueUrlAsync(queueName, cancellationToken, deadLetterQueueName: deadLetterQueueName).AnyContext();
        long? purgedBefore = await GetPurgedBeforeAsync(queueUrl, cancellationToken).AnyContext();
        LogNames(source, queueName, queueUrl);
        return new SqsMessageReceiver(this, source, options, queueUrl, _names.DeadLetter(source), null, purgedBefore);
    }

    private async Task<SqsMessageReceiver> CreateSubscriptionReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken)
    {
        string queueName = _names.Subscription(source.Topic!, source.Name);
        await SubscribeAsync(source, queueName, cancellationToken).AnyContext();
        return await CreateQueueReceiverAsync(source, options, queueName, cancellationToken).AnyContext();
    }

    private async Task<SqsMessageReceiver> CreateInstanceReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken)
    {
        string topicName = _names.Topic(source.Topic!);
        string topicArn = await GetTopicArnAsync(topicName, cancellationToken).AnyContext();
        string instancePrefix = _names.InstancePrefix(source.Topic!);
        bool fifo = _names.IsFifoTopic(source.Topic!);
        string queueName = SqsMessageTransportNames.NewInstance(instancePrefix, source.Name, fifo);

        var attributes = new Dictionary<string, string>();
        if (fifo)
            attributes[QueueAttributeName.FifoQueue] = "true";
        AddTopicPolicy(attributes, queueName, topicArn);

        var created = await Sqs.CreateQueueAsync(new CreateQueueRequest
        {
            QueueName = queueName,
            Attributes = attributes,
            Tags = new Dictionary<string, string> { [TopicTag] = topicName, [HeartbeatTag] = GetHeartbeat() }
        }, cancellationToken).AnyContext();

        string subscriptionArn;
        try
        {
            subscriptionArn = await SubscribeQueueAsync(created.QueueUrl, topicArn, cancellationToken).AnyContext();
        }
        catch
        {
            await DeleteQueueAsync(created.QueueUrl).AnyContext();
            throw;
        }

        Logger.LogInformation("{Source} receives from SQS queue {QueueName} ({QueueUrl}), subscribed to SNS topic {TopicName} ({TopicArn})", source, queueName, created.QueueUrl, topicName, topicArn);
        var instance = new SqsInstanceSubscription(topicArn, topicName, instancePrefix, queueName, created.QueueUrl, subscriptionArn);
        await SweepInstancesAsync(instance).AnyContext();
        return new SqsMessageReceiver(this, source, options, created.QueueUrl, null, instance, null);
    }

    /// <summary>
    /// Logs, once per source and transport, the SQS and SNS names a receiver uses, which differ from Foundatio's when
    /// they are prefixed, hashed or derived, so operators can find them without reading the transport's rules.
    /// </summary>
    private void LogNames(MessageSource source, string queueName, string queueUrl)
    {
        if (!Logger.IsEnabled(LogLevel.Information) || !_loggedSources.TryAdd(source, 0))
            return;

        switch (source.Kind)
        {
            case MessageSourceKind.Subscription:
                Logger.LogInformation("{Source} receives from SQS queue {QueueName} ({QueueUrl}), subscribed to SNS topic {TopicName}; its dead letters go to SQS queue {DeadLetterQueueName}",
                    source, queueName, queueUrl, _names.Topic(source.Topic!), _names.DeadLetter(source));
                break;
            case MessageSourceKind.DeadLetter:
                Logger.LogInformation("{Source} receives from SQS queue {QueueName} ({QueueUrl})", source, queueName, queueUrl);
                break;
            default:
                Logger.LogInformation("{Source} receives from SQS queue {QueueName} ({QueueUrl}); its dead letters go to SQS queue {DeadLetterQueueName}",
                    source, queueName, queueUrl, _names.DeadLetter(source));
                break;
        }
    }

    /// <summary>
    /// Sends to a queue. A single message goes through the queue's group commit, so single sends made at the same time
    /// share SendMessageBatch calls: one goes at once while fewer than <see cref="SendCallsBeforeBatching"/> calls are in
    /// flight, otherwise with the next call. Several messages go in batch calls of their own, and the first batch with
    /// a message that could not be sent throws. With <paramref name="deadLetterQueueName"/>, a queue created here gets the
    /// redrive policy to it.
    /// </summary>
    private async Task SendToQueueAsync(string queueName, IReadOnlyList<SqsEncodedMessage> messages, CancellationToken cancellationToken, string? deadLetterQueueName = null)
    {
        if (messages.Count == 1)
        {
            await _queueSends.GetOrAdd(queueName, static (name, state) => new SettlementBatcher<SqsEncodedMessage>(MaxBatchSize,
                (batch, token) => SendEachAsync(batch, b => state.Transport.SendQueueBatchAsync(name, b, token, state.DeadLetterQueueName),
                    SqsMessageTransportCodec.MaxQueueBrokerMessageSize, $"queue {name}"), maxCallsBeforeBatching: SendCallsBeforeBatching), (Transport: this, DeadLetterQueueName: deadLetterQueueName))
                .SendAsync(messages[0], cancellationToken).AnyContext();
            return;
        }

        foreach (var batch in Batch(messages, SqsMessageTransportCodec.MaxQueueBrokerMessageSize))
            ThrowIfAnyFailed(batch, await SendQueueBatchAsync(queueName, batch, cancellationToken, deadLetterQueueName).AnyContext(), $"queue {queueName}");
    }

    /// <summary>Publishes to a topic, single messages through the topic's group commit as <see cref="SendToQueueAsync"/> sends them.</summary>
    private async Task PublishAsync(string topicName, IReadOnlyList<SqsEncodedMessage> messages, CancellationToken cancellationToken)
    {
        if (messages.Count == 1)
        {
            await _topicSends.GetOrAdd(topicName, static (name, transport) => new SettlementBatcher<SqsEncodedMessage>(MaxBatchSize,
                (batch, token) => SendEachAsync(batch, b => transport.PublishBatchAsync(name, b, token), SqsMessageTransportCodec.MaxBrokerMessageSize, $"topic {name}"), maxCallsBeforeBatching: SendCallsBeforeBatching), this)
                .SendAsync(messages[0], cancellationToken).AnyContext();
            return;
        }

        foreach (var batch in Batch(messages, SqsMessageTransportCodec.MaxBrokerMessageSize))
            ThrowIfAnyFailed(batch, await PublishBatchAsync(topicName, batch, cancellationToken).AnyContext(), $"topic {topicName}");
    }

    /// <summary>
    /// The group commit's call: sends up to 10 single sends in as few batch calls as their size allows, and returns each
    /// one's error. A batch call that throws fails only the messages it carried.
    /// </summary>
    private static async Task<IReadOnlyList<Exception?>?> SendEachAsync(IReadOnlyList<SqsEncodedMessage> messages,
        Func<IReadOnlyList<SqsEncodedMessage>, Task<List<SendFailure>?>> sendBatch, int maxPayloadSize, string destination)
    {
        Exception?[]? errors = null;
        int offset = 0;
        foreach (var batch in Batch(messages, maxPayloadSize))
        {
            try
            {
                foreach (var failure in await sendBatch(batch).AnyContext() ?? [])
                {
                    int index = offset + IndexOf(batch, failure.Message);
                    (errors ??= new Exception?[messages.Count])[index] = new MessageBusException($"Could not send message {failure.Message.MessageId} to {destination}: {failure.Code} {failure.Reason}");
                }
            }
            catch (AmazonServiceException ex)
            {
                errors ??= new Exception?[messages.Count];
                for (int i = 0; i < batch.Count; i++)
                    errors[offset + i] = ex;
            }

            offset += batch.Count;
        }

        return errors;
    }

    private static int IndexOf(IReadOnlyList<SqsEncodedMessage> messages, SqsEncodedMessage message)
    {
        for (int i = 0; i < messages.Count; i++)
        {
            if (ReferenceEquals(messages[i], message))
                return i;
        }

        throw new InvalidOperationException($"Message {message.MessageId} is not in the batch.");
    }

    private static void ThrowIfAnyFailed(IReadOnlyList<SqsEncodedMessage> sent, List<SendFailure>? failed, string destination)
    {
        if (failed is not [var first, ..])
            return;

        throw new MessageBusException($"Could not send {failed.Count} of {sent.Count} messages to {destination}: {first.Code} {first.Reason}");
    }

    /// <summary>
    /// Sends one batch to a queue, creating the queue again if it is gone and retrying the entries SQS failed on its
    /// side. Returns the messages it could not send, or null when every one was sent.
    /// </summary>
    private async Task<List<SendFailure>?> SendQueueBatchAsync(string queueName, IReadOnlyList<SqsEncodedMessage> batch, CancellationToken cancellationToken,
        string? deadLetterQueueName = null)
    {
        var pending = batch;
        List<SendFailure>? failed = null;
        for (int attempt = 1; ; attempt++)
        {
            string queueUrl = await GetQueueUrlAsync(queueName, cancellationToken, deadLetterQueueName: deadLetterQueueName).AnyContext();
            SendMessageBatchResponse response;
            try
            {
                response = await Sqs.SendMessageBatchAsync(new SendMessageBatchRequest
                {
                    QueueUrl = queueUrl,
                    Entries = pending.Select((m, i) => new SendMessageBatchRequestEntry
                    {
                        Id = i.ToString(CultureInfo.InvariantCulture),
                        MessageBody = m.Body,
                        DelaySeconds = m.DelaySeconds > 0 ? m.DelaySeconds : null,
                        MessageGroupId = m.GroupId,
                        MessageDeduplicationId = m.DeduplicationId,
                        MessageAttributes = SqsMessageTransportCodec.ToSqsAttributes(m)
                    }).ToList()
                }, cancellationToken).AnyContext();
            }
            catch (QueueDoesNotExistException) when (attempt < MaxSendAttempts)
            {
                Logger.LogDebug("Queue {QueueName} does not exist or is not usable yet; creating it again", queueName);
                _queueUrls.TryRemove(queueName, out _);
                await Task.Delay(NewQueueRetryDelay * attempt, cancellationToken).AnyContext();
                continue;
            }

            pending = await TakeRetriesAsync(pending, response.Failed?.Select(f => (f.Id, f.Code, f.Message, f.SenderFault)), attempt, ref failed, cancellationToken).AnyContext();
            if (pending.Count == 0)
                return failed;
        }
    }

    /// <summary>Publishes one batch to a topic as <see cref="SendQueueBatchAsync"/> sends one to a queue.</summary>
    private async Task<List<SendFailure>?> PublishBatchAsync(string topicName, IReadOnlyList<SqsEncodedMessage> batch, CancellationToken cancellationToken)
    {
        var pending = batch;
        List<SendFailure>? failed = null;
        for (int attempt = 1; ; attempt++)
        {
            string topicArn = await GetTopicArnAsync(topicName, cancellationToken).AnyContext();
            PublishBatchResponse response;
            try
            {
                response = await Sns.PublishBatchAsync(new PublishBatchRequest
                {
                    TopicArn = topicArn,
                    PublishBatchRequestEntries = pending.Select((m, i) => new PublishBatchRequestEntry
                    {
                        Id = i.ToString(CultureInfo.InvariantCulture),
                        Message = m.Body,
                        MessageGroupId = m.GroupId,
                        MessageDeduplicationId = m.DeduplicationId,
                        MessageAttributes = SqsMessageTransportCodec.ToSnsAttributes(m)
                    }).ToList()
                }, cancellationToken).AnyContext();
            }
            catch (SnsNotFoundException) when (attempt < MaxSendAttempts)
            {
                Logger.LogDebug("Topic {Topic} no longer exists; creating it again", topicName);
                _topicArns.TryRemove(topicName, out _);
                continue;
            }

            pending = await TakeRetriesAsync(pending, response.Failed?.Select(f => (f.Id, f.Code, f.Message, f.SenderFault)), attempt, ref failed, cancellationToken).AnyContext();
            if (pending.Count == 0)
                return failed;
        }
    }

    /// <summary>
    /// Sorts the entries a batch call failed, identified by their position in <paramref name="sent"/>: those SQS or SNS
    /// failed on its side are returned to be sent again, after a backoff, until the last attempt; the rest are added
    /// to <paramref name="failed"/>.
    /// </summary>
    private static Task<IReadOnlyList<SqsEncodedMessage>> TakeRetriesAsync(IReadOnlyList<SqsEncodedMessage> sent,
        IEnumerable<(string Id, string Code, string Message, bool? SenderFault)>? failures, int attempt, ref List<SendFailure>? failed, CancellationToken cancellationToken)
    {
        List<SqsEncodedMessage>? retries = null;
        foreach (var (id, code, message, senderFault) in failures ?? [])
        {
            if (!Int32.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) || index < 0 || index >= sent.Count)
                continue;

            if (senderFault is true || attempt >= MaxSendAttempts)
                (failed ??= []).Add(new SendFailure(sent[index], code, message));
            else
                (retries ??= []).Add(sent[index]);
        }

        return retries is null ? Task.FromResult<IReadOnlyList<SqsEncodedMessage>>([]) : DelayRetriesAsync(retries, attempt, cancellationToken);
    }

    private static async Task<IReadOnlyList<SqsEncodedMessage>> DelayRetriesAsync(List<SqsEncodedMessage> retries, int attempt, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).AnyContext();
        return retries;
    }

    /// <summary>A message a batch call could not send, with SQS's or SNS's error code and message.</summary>
    private readonly record struct SendFailure(SqsEncodedMessage Message, string Code, string Reason);

    /// <summary>Splits messages into batches SQS and SNS accept: at most 10 entries and 1 MiB (SQS) or 256 KiB (SNS) in total.</summary>
    private static IEnumerable<IReadOnlyList<SqsEncodedMessage>> Batch(IReadOnlyList<SqsEncodedMessage> messages, int maxPayloadSize)
    {
        var batch = new List<SqsEncodedMessage>(Math.Min(messages.Count, MaxBatchSize));
        int size = 0;
        foreach (var message in messages)
        {
            if (batch.Count > 0 && (batch.Count == MaxBatchSize || size + message.Size > maxPayloadSize))
            {
                yield return batch;
                batch = new List<SqsEncodedMessage>(MaxBatchSize);
                size = 0;
            }

            batch.Add(message);
            size += message.Size;
        }

        if (batch.Count > 0)
            yield return batch;
    }

    /// <summary>
    /// Returns the queue's URL, creating the queue if needed, with the policy letting <paramref name="topicArn"/> send to
    /// it if given. With <paramref name="deadLetterQueueName"/>, the queue of a source, it gets the redrive policy to that
    /// queue, whether it is created or already exists. Resolved once per queue and transport.
    /// </summary>
    private Task<string> GetQueueUrlAsync(string queueName, CancellationToken cancellationToken, string? topicArn = null, string? deadLetterQueueName = null) =>
        GetOrCreateAsync(_queueUrls, queueName, () => ResolveQueueUrlAsync(queueName, topicArn, deadLetterQueueName), cancellationToken);

    /// <summary>Returns the queue's URL without creating it, or <c>null</c> when it does not exist. A URL found is cached.</summary>
    private async Task<string?> FindQueueUrlAsync(string queueName, CancellationToken cancellationToken)
    {
        if (await GetCachedAsync(_queueUrls, queueName).AnyContext() is { } cached)
            return cached;

        string queueUrl;
        try
        {
            queueUrl = (await Sqs.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = queueName }, cancellationToken).AnyContext()).QueueUrl;
        }
        catch (QueueDoesNotExistException)
        {
            return null;
        }

        _queueUrls.TryAdd(queueName, new Lazy<Task<string>>(Task.FromResult(queueUrl)));
        return queueUrl;
    }

    /// <summary>The queue's name, and its URL and ARN when it exists.</summary>
    private async Task<BrokerEntityAddress> GetQueueAddressAsync(string queueName, CancellationToken cancellationToken)
    {
        if (await FindQueueUrlAsync(queueName, cancellationToken).AnyContext() is not { } queueUrl)
            return new BrokerEntityAddress(queueName);

        try
        {
            var attributes = await Sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest { QueueUrl = queueUrl, AttributeNames = [QueueAttributeName.QueueArn] }, cancellationToken).AnyContext();
            return new BrokerEntityAddress(queueName) { Url = queueUrl, ResourceId = attributes.Attributes?.GetValueOrDefault(QueueAttributeName.QueueArn) };
        }
        catch (QueueDoesNotExistException)
        {
            return new BrokerEntityAddress(queueName);
        }
    }

    /// <summary>The queue's visible, delayed and hidden message counts, all 0 when the queue does not exist, and null where SQS does not report one.</summary>
    private async Task<(long? Visible, long? Delayed, long? Hidden)> GetQueueCountsAsync(string queueName, CancellationToken cancellationToken)
    {
        string? queueUrl = await FindQueueUrlAsync(queueName, cancellationToken).AnyContext();
        if (queueUrl is null)
            return (0, 0, 0);

        GetQueueAttributesResponse response;
        try
        {
            response = await Sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest
            {
                QueueUrl = queueUrl,
                AttributeNames = [QueueAttributeName.ApproximateNumberOfMessages, QueueAttributeName.ApproximateNumberOfMessagesDelayed, QueueAttributeName.ApproximateNumberOfMessagesNotVisible]
            }, cancellationToken).AnyContext();
        }
        catch (QueueDoesNotExistException)
        {
            return (0, 0, 0);
        }

        return (GetNumber(response.Attributes, QueueAttributeName.ApproximateNumberOfMessages),
            GetNumber(response.Attributes, QueueAttributeName.ApproximateNumberOfMessagesDelayed),
            GetNumber(response.Attributes, QueueAttributeName.ApproximateNumberOfMessagesNotVisible));
    }

    private Task<string> GetTopicArnAsync(string topicName, CancellationToken cancellationToken) =>
        GetOrCreateAsync(_topicArns, topicName, async () =>
        {
            var response = await Sns.CreateTopicAsync(new CreateTopicRequest
            {
                Name = topicName,
                Attributes = SqsMessageTransportNames.IsFifoName(topicName) ? new Dictionary<string, string> { ["FifoTopic"] = "true" } : null
            }).AnyContext();

            Logger.LogDebug("Using topic {TopicArn}", response.TopicArn);
            return response.TopicArn;
        }, cancellationToken);

    private async Task<string> ResolveQueueUrlAsync(string queueName, string? topicArn, string? deadLetterQueueName)
    {
        var (queueUrl, created) = await FindOrCreateQueueAsync(queueName, topicArn).AnyContext();
        if (Options.MaxReceiveCount is null)
            deadLetterQueueName = null;
        if (!created || deadLetterQueueName is not null)
            await EnsureQueueAttributesAsync(queueName, queueUrl, deadLetterQueueName).AnyContext();

        return queueUrl;
    }

    /// <summary>
    /// Brings a queue up to what the transport creates: SQS's largest message size, 1 MiB, for a queue created when
    /// the limit was 256 KiB, and, with <paramref name="deadLetterQueueName"/>, the redrive policy that moves a message
    /// to that queue, created if needed, once SQS has handed it out <see cref="SqsMessageTransportOptions.MaxReceiveCount"/>
    /// times. One GetQueueAttributes call, and a SetQueueAttributes call for what differs. A failure is logged, not
    /// thrown: the queue still works, and Foundatio dead-letters messages itself.
    /// </summary>
    private async Task EnsureQueueAttributesAsync(string queueName, string queueUrl, string? deadLetterQueueName)
    {
        try
        {
            var response = await WhenQueueIsUsableAsync(() => Sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest
            {
                QueueUrl = queueUrl,
                AttributeNames = [QueueAttributeName.QueueArn, QueueAttributeName.RedrivePolicy, QueueAttributeName.MaximumMessageSize]
            }), CancellationToken.None).AnyContext();

            var attributes = response.Attributes ?? [];
            var changes = new Dictionary<string, string>();
            if (GetNumber(attributes, QueueAttributeName.MaximumMessageSize) < SqsMessageTransportCodec.MaxQueueBrokerMessageSize)
                changes[QueueAttributeName.MaximumMessageSize] = SqsMessageTransportCodec.MaxQueueBrokerMessageSize.ToString(CultureInfo.InvariantCulture);

            if (deadLetterQueueName is not null && Options.MaxReceiveCount is { } maxReceiveCount
                && attributes.GetValueOrDefault(QueueAttributeName.QueueArn) is { } queueArn
                && SqsMessageTransportRedrive.GetQueueArn(queueArn, deadLetterQueueName) is { } deadLetterQueueArn
                && !SqsMessageTransportRedrive.Matches(attributes.GetValueOrDefault(QueueAttributeName.RedrivePolicy), deadLetterQueueArn, maxReceiveCount))
            {
                await GetQueueUrlAsync(deadLetterQueueName, CancellationToken.None).AnyContext();
                changes[QueueAttributeName.RedrivePolicy] = SqsMessageTransportRedrive.Create(deadLetterQueueArn, maxReceiveCount);
            }

            if (changes.Count == 0)
                return;

            await Sqs.SetQueueAttributesAsync(new SetQueueAttributesRequest { QueueUrl = queueUrl, Attributes = changes }).AnyContext();
            Logger.LogDebug("Set {Attributes} of queue {QueueName}", String.Join(", ", changes.Keys), queueName);
        }
        catch (AmazonServiceException ex)
        {
            Logger.LogWarning(ex, "Could not update the redrive policy or message size of queue {QueueName}; a message whose handler crashes the process is still dead-lettered by Foundatio", queueName);
        }
    }

    private async Task<(string QueueUrl, bool Created)> FindOrCreateQueueAsync(string queueName, string? topicArn)
    {
        try
        {
            return ((await Sqs.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = queueName }).AnyContext()).QueueUrl, false);
        }
        catch (QueueDoesNotExistException)
        {
        }

        var attributes = new Dictionary<string, string>(_queueAttributes);
        if (SqsMessageTransportNames.IsFifoName(queueName))
            attributes[QueueAttributeName.FifoQueue] = "true";
        if (topicArn is not null)
            AddTopicPolicy(attributes, queueName, topicArn);

        try
        {
            var response = await Sqs.CreateQueueAsync(new CreateQueueRequest
            {
                QueueName = queueName,
                Attributes = attributes
            }).AnyContext();

            Logger.LogDebug("Created queue {QueueName}", queueName);
            return (response.QueueUrl, true);
        }
        catch (QueueNameExistsException)
        {
            return ((await Sqs.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = queueName }).AnyContext()).QueueUrl, false);
        }
    }

    /// <summary>
    /// The time of the queue's last purge, on the queue's own clock: receivers discard messages sent before it. Read
    /// when a receiver opens; a receiver left open across a deletion keeps delivering its source's older messages.
    /// </summary>
    private async Task<long?> GetPurgedBeforeAsync(string queueUrl, CancellationToken cancellationToken)
    {
        var response = await WhenQueueIsUsableAsync(() => Sqs.ListQueueTagsAsync(new ListQueueTagsRequest { QueueUrl = queueUrl }, cancellationToken), cancellationToken).AnyContext();
        return GetNumber(response.Tags, PurgedBeforeTag);
    }

    /// <summary>
    /// Adds the policy letting the topic send to the queue to the attributes of a queue being created, so SNS can deliver
    /// to it at once: a policy set on an existing queue can take a minute to apply, and SNS drops the messages it is
    /// not allowed to deliver.
    /// </summary>
    private static void AddTopicPolicy(Dictionary<string, string> attributes, string queueName, string topicArn)
    {
        string[] parts = topicArn.Split(':');
        if (parts.Length == 6)
            attributes[QueueAttributeName.Policy] = SqsMessageTransportPolicy.Create($"{parts[0]}:{parts[1]}:sqs:{parts[3]}:{parts[4]}:{queueName}", topicArn);
    }

    /// <summary>Retries for a couple of seconds while SQS reports a queue missing: a new queue can take a second to become usable.</summary>
    private static async Task<T> WhenQueueIsUsableAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await operation().AnyContext();
            }
            catch (QueueDoesNotExistException) when (attempt < MaxNewQueueAttempts)
            {
                await Task.Delay(NewQueueRetryDelay * attempt, cancellationToken).AnyContext();
            }
        }
    }

    /// <summary>
    /// Subscribes the queue to the topic, creating both if needed. Done on every receiver and every send to the
    /// subscription, not cached, so a subscription deleted by another process is restored; SNS returns the existing
    /// subscription when there is one.
    /// </summary>
    private async Task SubscribeAsync(MessageSource subscription, string queueName, CancellationToken cancellationToken)
    {
        string topicArn = await GetTopicArnAsync(_names.Topic(subscription.Topic!), cancellationToken).AnyContext();
        string queueUrl = await GetQueueUrlAsync(queueName, cancellationToken, topicArn, _names.DeadLetter(subscription)).AnyContext();
        await SubscribeQueueAsync(queueUrl, topicArn, cancellationToken).AnyContext();
    }

    /// <summary>
    /// Allows the topic to send to the queue, keeping the queue's other policy statements, then subscribes it with raw
    /// delivery. A queue created by the transport already has the permission, so its policy is not changed.
    /// </summary>
    private async Task<string> SubscribeQueueAsync(string queueUrl, string topicArn, CancellationToken cancellationToken)
    {
        var attributes = await WhenQueueIsUsableAsync(() => Sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest
        {
            QueueUrl = queueUrl,
            AttributeNames = [QueueAttributeName.QueueArn, QueueAttributeName.Policy]
        }, cancellationToken), cancellationToken).AnyContext();

        string queueArn = attributes.Attributes?.GetValueOrDefault(QueueAttributeName.QueueArn)
            ?? throw new MessageBusException($"Queue {queueUrl} did not report its ARN.");

        string? policy = SqsMessageTransportPolicy.Merge(attributes.Attributes.GetValueOrDefault(QueueAttributeName.Policy), queueArn, topicArn);
        if (policy is not null)
        {
            await Sqs.SetQueueAttributesAsync(new SetQueueAttributesRequest
            {
                QueueUrl = queueUrl,
                Attributes = new Dictionary<string, string> { [QueueAttributeName.Policy] = policy }
            }, cancellationToken).AnyContext();
        }

        try
        {
            var response = await Sns.SubscribeAsync(new SubscribeRequest
            {
                TopicArn = topicArn,
                Protocol = "sqs",
                Endpoint = queueArn,
                ReturnSubscriptionArn = true,
                Attributes = new Dictionary<string, string> { ["RawMessageDelivery"] = "true" }
            }, cancellationToken).AnyContext();

            return response.SubscriptionArn;
        }
        catch (InvalidParameterException)
        {
            // The queue may already be subscribed with other attributes, for example without raw delivery.
            string? existing = (await ListSubscriptionsAsync(topicArn, MaxSubscriptionPagesPerDelete, cancellationToken).AnyContext())
                .FirstOrDefault(s => s.Protocol == "sqs" && s.Endpoint == queueArn)?.SubscriptionArn;
            if (existing is null)
                throw;

            await Sns.SetSubscriptionAttributesAsync(new SetSubscriptionAttributesRequest
            {
                SubscriptionArn = existing,
                AttributeName = "RawMessageDelivery",
                AttributeValue = "true"
            }, cancellationToken).AnyContext();

            return existing;
        }
    }

    /// <summary>
    /// Whether a durable subscription's queue still lets its topic send to it. <see cref="IMessageTransport.DeleteAsync"/>
    /// removes that permission with the subscription, and every receiver and send to the subscription adds it back.
    /// </summary>
    internal async Task<bool> IsSubscribedAsync(MessageSource source, string queueUrl, CancellationToken cancellationToken)
    {
        var attributes = await Sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest
        {
            QueueUrl = queueUrl,
            AttributeNames = [QueueAttributeName.QueueArn, QueueAttributeName.Policy]
        }, cancellationToken).AnyContext();

        if (attributes.Attributes?.GetValueOrDefault(QueueAttributeName.QueueArn) is not { } queueArn)
            return true;

        string topicName = _names.Topic(source.Topic!);
        if ((await GetCachedAsync(_topicArns, topicName).AnyContext() ?? GetTopicArn(queueArn, topicName)) is not { } topicArn)
            return true;

        return SqsMessageTransportPolicy.Merge(attributes.Attributes.GetValueOrDefault(QueueAttributeName.Policy), queueArn, topicArn) is null;
    }

    /// <summary>
    /// Removes every subscription of the topic that delivers to the queue, then the topic's permission to send to it,
    /// so a subscription SNS has not finished removing cannot deliver either. Creates nothing.
    /// </summary>
    private async Task UnsubscribeAsync(string topic, string queueName, CancellationToken cancellationToken)
    {
        string? queueUrl = await FindQueueUrlAsync(queueName, cancellationToken).AnyContext();
        if (queueUrl is null)
            return;

        GetQueueAttributesResponse attributes;
        try
        {
            attributes = await Sqs.GetQueueAttributesAsync(new GetQueueAttributesRequest
            {
                QueueUrl = queueUrl,
                AttributeNames = [QueueAttributeName.QueueArn, QueueAttributeName.Policy]
            }, cancellationToken).AnyContext();
        }
        catch (QueueDoesNotExistException)
        {
            return;
        }

        string? queueArn = attributes.Attributes?.GetValueOrDefault(QueueAttributeName.QueueArn);
        if (queueArn is null)
            return;

        string topicName = _names.Topic(topic);
        string? topicArn = await GetCachedAsync(_topicArns, topicName).AnyContext() ?? GetTopicArn(queueArn, topicName);
        if (topicArn is null)
            return;

        foreach (var subscription in await ListSubscriptionsAsync(topicArn, MaxSubscriptionPagesPerDelete, cancellationToken).AnyContext())
        {
            if (subscription.Protocol == "sqs" && subscription.Endpoint == queueArn)
                await UnsubscribeAsync(subscription.SubscriptionArn).AnyContext();
        }

        string? policy = SqsMessageTransportPolicy.Remove(attributes.Attributes!.GetValueOrDefault(QueueAttributeName.Policy), queueArn, topicArn);
        if (policy is not null)
        {
            await Sqs.SetQueueAttributesAsync(new SetQueueAttributesRequest
            {
                QueueUrl = queueUrl,
                Attributes = new Dictionary<string, string> { [QueueAttributeName.Policy] = policy }
            }, cancellationToken).AnyContext();
        }

        Logger.LogDebug("Unsubscribed queue {QueueName} from topic {Topic}", queueName, topicName);
    }

    /// <summary>
    /// Deletes the messages the queue held when the purge started, without deleting the queue, and tags the queue with
    /// the purge's time on the queue's own clock so receivers discard older messages the purge did not see (delayed,
    /// hidden until due, or held by a receiver). Messages sent during the purge are kept. SQS's PurgeQueue is not
    /// used: it runs once a minute at most and may also delete messages sent during the following minute.
    /// </summary>
    private async Task PurgeAsync(string queueName, CancellationToken cancellationToken)
    {
        string? queueUrl = await FindQueueUrlAsync(queueName, cancellationToken).AnyContext();
        if (queueUrl is null)
            return;

        try
        {
            var purge = await SqsMessageTransportPurge.RunAsync(Sqs, queueUrl, SqsMessageTransportNames.IsFifoName(queueName), Logger, cancellationToken).AnyContext();
            if (purge.PurgedBefore is { } before)
            {
                await Sqs.TagQueueAsync(new TagQueueRequest
                {
                    QueueUrl = queueUrl,
                    Tags = new Dictionary<string, string> { [PurgedBeforeTag] = before.ToString(CultureInfo.InvariantCulture) }
                }, cancellationToken).AnyContext();
            }
            else
            {
                Logger.LogWarning("Purged queue {QueueName} without receiving its marker; messages that were in flight or delayed may still be delivered", queueName);
            }

            Logger.LogDebug("Purged {Count} messages from queue {QueueName}", purge.Deleted, queueName);
        }
        catch (QueueDoesNotExistException)
        {
            _queueUrls.TryRemove(queueName, out _);
        }
    }

    /// <summary>The ARN of a topic in the queue's account and region, built without creating the topic.</summary>
    private static string? GetTopicArn(string queueArn, string topicName)
    {
        string[] parts = queueArn.Split(':');
        return parts.Length == 6 ? $"{parts[0]}:{parts[1]}:sns:{parts[3]}:{parts[4]}:{topicName}" : null;
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string topicArn, int maxPages, CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<Subscription>();
        string? nextToken = null;
        for (int page = 0; page < maxPages; page++)
        {
            ListSubscriptionsByTopicResponse response;
            try
            {
                response = await Sns.ListSubscriptionsByTopicAsync(new ListSubscriptionsByTopicRequest { TopicArn = topicArn, NextToken = nextToken }, cancellationToken).AnyContext();
            }
            catch (SnsNotFoundException)
            {
                break;
            }

            if (response.Subscriptions is not null)
                subscriptions.AddRange(response.Subscriptions);

            nextToken = response.NextToken;
            if (String.IsNullOrEmpty(nextToken))
                break;
        }

        return subscriptions;
    }

    /// <summary>
    /// Removes instance queues of the topic whose heartbeat lapsed. Called when an instance receiver opens and on its
    /// heartbeats, but runs at most once per <see cref="SweepIntervalInTimeouts"/> instance timeouts per topic and
    /// transport, and checks at most <see cref="MaxInstanceChecksPerSweep"/> queues, so the cost grows linearly with
    /// the number of instances rather than quadratically.
    /// </summary>
    internal async Task SweepInstancesAsync(SqsInstanceSubscription own)
    {
        long now = Stopwatch.GetTimestamp();
        long last = _lastSweeps.GetOrAdd(own.TopicName, 0);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < Options.InstanceSubscriptionTimeout * SweepIntervalInTimeouts)
            return;
        if (!_lastSweeps.TryUpdate(own.TopicName, now, last))
            return;

        try
        {
            var listed = await Sqs.ListQueuesAsync(new ListQueuesRequest { QueueNamePrefix = own.InstancePrefix, MaxResults = 1000 }).AnyContext();
            var candidates = (listed.QueueUrls ?? []).Where(url => GetQueueName(url) != own.QueueName).ToArray();
            Random.Shared.Shuffle(candidates);

            long staleBefore = DateTimeOffset.UtcNow.Subtract(Options.InstanceSubscriptionTimeout).ToUnixTimeSeconds();
            var checks = await Task.WhenAll(candidates.Take(MaxInstanceChecksPerSweep).Select(async queueUrl =>
            {
                Dictionary<string, string>? tags;
                try
                {
                    tags = (await Sqs.ListQueueTagsAsync(new ListQueueTagsRequest { QueueUrl = queueUrl }).AnyContext()).Tags;
                }
                catch (QueueDoesNotExistException)
                {
                    return null;
                }

                if (tags?.GetValueOrDefault(TopicTag) != own.TopicName)
                    return null;

                bool isStale = !Int64.TryParse(tags.GetValueOrDefault(HeartbeatTag), NumberStyles.Integer, CultureInfo.InvariantCulture, out long heartbeat) || heartbeat < staleBefore;
                return isStale ? queueUrl : null;
            })).AnyContext();

            var stale = checks.OfType<string>().ToList();
            if (stale.Count == 0)
                return;

            var subscriptions = await ListSubscriptionsAsync(own.TopicArn, MaxSubscriptionPagesPerSweep).AnyContext();
            foreach (string queueUrl in stale)
            {
                string queueName = GetQueueName(queueUrl);
                foreach (var subscription in subscriptions.Where(s => s.Protocol == "sqs" && s.Endpoint?.EndsWith(":" + queueName, StringComparison.Ordinal) == true))
                    await UnsubscribeAsync(subscription.SubscriptionArn).AnyContext();

                await DeleteQueueAsync(queueUrl).AnyContext();
            }

            Logger.LogInformation("Removed {Count} stale instance subscriptions of topic {Topic}", stale.Count, own.TopicName);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not remove stale instance subscriptions of topic {Topic}", own.TopicName);
        }
    }

    private async Task UnsubscribeAsync(string subscriptionArn)
    {
        try
        {
            await Sns.UnsubscribeAsync(new UnsubscribeRequest { SubscriptionArn = subscriptionArn }).AnyContext();
        }
        catch (SnsNotFoundException)
        {
        }
    }

    private async Task DeleteQueueAsync(string queueUrl)
    {
        try
        {
            await Sqs.DeleteQueueAsync(new DeleteQueueRequest { QueueUrl = queueUrl }).AnyContext();
        }
        catch (QueueDoesNotExistException)
        {
        }
    }

    // Heartbeats are compared across processes, so they keep real time even when TimeProvider is a test's fake clock.
    private static string GetHeartbeat() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static string GetQueueName(string queueUrl) => queueUrl[(queueUrl.LastIndexOf('/') + 1)..];

    private static int GetDelaySeconds(DateTimeOffset? deliverAt, DateTimeOffset now)
    {
        if (deliverAt is not { } at || at <= now)
            return 0;

        return (int)Math.Min(Math.Ceiling((at - now).TotalSeconds), MaxNativeDelay.TotalSeconds);
    }

    /// <summary>A value already resolved by <see cref="GetOrCreateAsync"/>, without resolving it.</summary>
    private static async Task<string?> GetCachedAsync(ConcurrentDictionary<string, Lazy<Task<string>>> cache, string key)
    {
        if (!cache.TryGetValue(key, out var entry) || !entry.IsValueCreated)
            return null;

        var task = entry.Value;
        return task.IsCompletedSuccessfully ? await task.AnyContext() : null;
    }

    private static async Task<string> GetOrCreateAsync(ConcurrentDictionary<string, Lazy<Task<string>>> cache, string key, Func<Task<string>> factory, CancellationToken cancellationToken)
    {
        var entry = cache.GetOrAdd(key, static (_, create) => new Lazy<Task<string>>(create), factory);
        try
        {
            return await entry.Value.WaitAsync(cancellationToken).AnyContext();
        }
        catch when (entry.Value.IsFaulted || entry.Value.IsCanceled)
        {
            cache.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, entry));
            throw;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);

    private static IAmazonSQS CreateSqsClient(SqsMessageTransportOptions options)
    {
        var (credentials, region, serviceUrl) = GetConnection(options);
        return serviceUrl is null
            ? new AmazonSQSClient(credentials, region)
            : new AmazonSQSClient(credentials, new AmazonSQSConfig { ServiceURL = serviceUrl, AuthenticationRegion = region?.SystemName ?? RegionEndpoint.USEast1.SystemName });
    }

    private static IAmazonSimpleNotificationService CreateSnsClient(SqsMessageTransportOptions options)
    {
        var (credentials, region, serviceUrl) = GetConnection(options);
        return serviceUrl is null
            ? new AmazonSimpleNotificationServiceClient(credentials, region)
            : new AmazonSimpleNotificationServiceClient(credentials, new AmazonSimpleNotificationServiceConfig { ServiceURL = serviceUrl, AuthenticationRegion = region?.SystemName ?? RegionEndpoint.USEast1.SystemName });
    }

    private static (AWSCredentials Credentials, RegionEndpoint? Region, string? ServiceUrl) GetConnection(SqsMessageTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var builder = String.IsNullOrEmpty(options.ConnectionString)
            ? new SqsMessageTransportConnectionStringBuilder()
            : new SqsMessageTransportConnectionStringBuilder(options.ConnectionString);

        var credentials = builder.GetCredentials() ?? DefaultAWSCredentialsIdentityResolver.GetCredentials();
        var region = builder.GetRegion() ?? (String.IsNullOrEmpty(builder.ServiceUrl) ? FallbackRegionFactory.GetRegionEndpoint() : null);
        return (credentials, region, String.IsNullOrEmpty(builder.ServiceUrl) ? null : builder.ServiceUrl);
    }
}

internal sealed record SqsInstanceSubscription(string TopicArn, string TopicName, string InstancePrefix, string QueueName, string QueueUrl, string SubscriptionArn);
