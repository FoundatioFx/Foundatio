using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Outbox;
using Foundatio.Messaging.Transport;
using Foundatio.Serializer;
using Foundatio.Testing;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging;

internal sealed class MessageClient : IMessageClient
{
    private const int MaxReportedMessageTypes = 1024;
    private static readonly int[] FirstIndex = [0];

    private readonly MessagingRuntime _runtime;
    private readonly ILogger _logger;
    private readonly string _queueSystem;
    private readonly string _topicSystem;
    private readonly IReadOnlyList<MessageHandlerRegistration> _handlers;
    private readonly ConcurrentDictionary<string, byte> _reportedUnsupportedOptions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Type, byte> _checkedSends = new();
    private readonly ConcurrentDictionary<Type, byte> _checkedPublishes = new();

    /// <param name="runtime">The runtime it sends on.</param>
    /// <param name="handlers">This app's registered handlers, to warn when a message is sent to the wrong kind of handler.</param>
    public MessageClient(MessagingRuntime runtime, IReadOnlyList<MessageHandlerRegistration>? handlers = null)
    {
        _runtime = runtime;
        _handlers = handlers ?? [];
        _logger = runtime.LoggerFactory.CreateLogger<MessageClient>();
        _queueSystem = MessagingInstruments.GetSystemName(runtime.QueueTransport);
        _topicSystem = ReferenceEquals(runtime.TopicTransport, runtime.QueueTransport) ? _queueSystem : MessagingInstruments.GetSystemName(runtime.TopicTransport);
    }

    public Task<string> SendAsync<T>(T message, SendOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        string id = options?.MessageId ?? NewMessageId();
        return SendCoreAsync(MessageDestinationKind.Queue, [message], [id], null, options, options?.Queue, isBatch: false, id, cancellationToken);
    }

    public Task<IReadOnlyList<string>> SendBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, SendOptions? options = null, CancellationToken cancellationToken = default) where T : class
        => SendBatchCoreAsync(MessageDestinationKind.Queue, messages, keys, options, options?.Queue, cancellationToken);

    public Task<string> PublishAsync<T>(T message, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        string id = options?.MessageId ?? NewMessageId();
        return SendCoreAsync(MessageDestinationKind.Topic, [message], [id], null, options, options?.Topic, isBatch: false, id, cancellationToken);
    }

    public Task<IReadOnlyList<string>> PublishBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
        => SendBatchCoreAsync(MessageDestinationKind.Topic, messages, keys, options, options?.Topic, cancellationToken);

    private Task<IReadOnlyList<string>> SendBatchCoreAsync<T>(MessageDestinationKind kind, IEnumerable<T> messages, Func<T, MessageKeys>? keySelector,
        DeliveryOptions? options, string? destinationOverride, CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(messages);
        var items = messages as IReadOnlyList<T> ?? messages.ToList();
        var ids = new string[items.Count];
        MessageKeys[]? keys = keySelector is null ? null : new MessageKeys[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(items[i], nameof(messages));
            if (keys is not null)
                keys[i] = keySelector!(items[i]);

            ids[i] = keys?[i].MessageId ?? NewMessageId();
        }

        return SendCoreAsync<T, IReadOnlyList<string>>(kind, items, ids, keys, options, destinationOverride, isBatch: true, ids, cancellationToken);
    }

    /// <summary>Sends <paramref name="items"/> with the matching <paramref name="ids"/> and <paramref name="keys"/>, and returns <paramref name="result"/>.</summary>
    private async Task<TResult> SendCoreAsync<T, TResult>(MessageDestinationKind kind, IReadOnlyList<T> items, string[] ids, MessageKeys[]? keys, DeliveryOptions? options,
        string? destinationOverride, bool isBatch, TResult result, CancellationToken cancellationToken) where T : class
    {
        if (items.Count == 0)
            return result;

        if (isBatch && (options?.MessageId is not null || options?.DeduplicationId is not null))
            throw new ArgumentException("MessageId and DeduplicationId identify a single message and cannot be used for a batch; pass a MessageKeys selector to give each message its own.", nameof(options));

        if (options is { Delay: not null, DeliverAt: not null })
            throw new ArgumentException("Set Delay or DeliverAt, not both.", nameof(options));
        if (options?.Headers is { Count: > 0 } applicationHeaders)
            ValidateApplicationHeaders(applicationHeaders);

        ValidateIdLength(options?.MessageId, nameof(DeliveryOptions.MessageId));
        ValidateIdLength(options?.GroupKey, nameof(DeliveryOptions.GroupKey));
        ValidateIdLength(options?.DeduplicationId, nameof(DeliveryOptions.DeduplicationId));
        bool anyGroupKey = options?.GroupKey is not null;
        bool anyDeduplicationId = options?.DeduplicationId is not null;
        if (keys is not null)
        {
            foreach (var key in keys)
            {
                ValidateIdLength(key.MessageId, nameof(MessageKeys.MessageId));
                ValidateIdLength(key.GroupKey, nameof(MessageKeys.GroupKey));
                ValidateIdLength(key.DeduplicationId, nameof(MessageKeys.DeduplicationId));
                anyGroupKey |= key.GroupKey is not null;
                anyDeduplicationId |= key.DeduplicationId is not null;
            }
        }

        var transport = _runtime.GetTransport(kind);
        var capabilities = transport.Capabilities;
        var scope = TransactionalScope.Current;
        var writer = scope?.OutboxWriter;
        var deferTo = scope is not null && writer is null ? GetDeferral(scope, transport, kind, items[0].GetType()) : null;
        if (anyGroupKey || anyDeduplicationId)
            CheckUnsupportedOptions(kind, anyGroupKey, anyDeduplicationId, transport, items, destinationOverride);

        var now = _runtime.TimeProvider.GetUtcNow();
        var deliverAt = options?.DeliverAt ?? (options?.Delay is { } delay ? now.Add(delay) : null);
        if (deliverAt <= now)
            deliverAt = null;

        DateTimeOffset? nativeDeliverAt = deliverAt;
        var maxDelay = kind == MessageDestinationKind.Topic ? capabilities.MaxPublishDelay : capabilities.MaxDelay;
        if (deliverAt is { } requested && maxDelay is { } limit && requested - now > limit)
        {
            if (kind == MessageDestinationKind.Topic)
            {
                throw new MessageBusException(limit == TimeSpan.Zero
                    ? "This transport does not support delayed publishes. Send a command instead, or schedule a job."
                    : $"This transport supports publish delays up to {limit}. Send a command instead, or schedule a job.");
            }

            if (limit == TimeSpan.Zero)
                throw new MessageBusException("This transport does not support delayed delivery.");

            // Longer delays hop: the message is delivered at the limit and re-sent until it is due.
            nativeDeliverAt = now.Add(limit);
        }

        string? correlationId = options?.CorrelationId ?? MessageContext.Current?.CorrelationId;
        var headerValues = new SendHeaders(
            now.ToString("O", CultureInfo.InvariantCulture),
            options?.TimeToLive is { } ttl ? now.Add(ttl).ToString("O", CultureInfo.InvariantCulture) : null,
            deliverAt is { } requestedAt && nativeDeliverAt != deliverAt ? requestedAt.ToString("O", CultureInfo.InvariantCulture) : null,
            correlationId);
        var batch = new SendBatch<T>(items, ids, keys, options, nativeDeliverAt, headerValues, now);

        // One message, the usual case, goes to its route's destination without grouping the batch by destination.
        if (items.Count == 1)
        {
            await SendGroupAsync(kind, GetDestinationName(kind, items[0], destinationOverride), batch, FirstIndex, transport, writer, deferTo, cancellationToken).AnyContext();
            return result;
        }

        var groups = Enumerable.Range(0, items.Count).GroupBy(i => GetDestinationName(kind, items[i], destinationOverride));
        foreach (var group in groups)
            await SendGroupAsync(kind, group.Key, batch, group.ToList(), transport, writer, deferTo, cancellationToken).AnyContext();

        return result;
    }

    private string GetDestinationName<T>(MessageDestinationKind kind, T message, string? destinationOverride) where T : class
    {
        var route = _runtime.Types.GetRoute(message.GetType());
        route.ThrowIfMisdirected(kind);
        if (destinationOverride is not null)
            return MessageTypeRegistry.ValidateName(destinationOverride, "options");

        return kind == MessageDestinationKind.Queue ? route.Queue : route.Topic;
    }

    /// <summary>
    /// The scope that holds a send on <paramref name="transport"/> until its transaction commits, or null when the
    /// transport writes in the scope's transaction itself.
    /// </summary>
    /// <exception cref="InvalidOperationException">The send can neither join the scope's transaction nor wait for its commit.</exception>
    private static TransactionalScope? GetDeferral(TransactionalScope scope, IMessageTransport transport, MessageDestinationKind kind, Type messageType)
    {
        if (transport is ITransactionalScopeParticipant participant && participant.CanJoin(scope))
            return null;

        string operation = kind == MessageDestinationKind.Topic ? "publish" : "send";
        string name = MessagingInstruments.GetSystemName(transport);
        if (transport is InMemoryMessageTransport)
        {
            if (scope.ReportsOutcome)
                return scope;

            throw new InvalidOperationException($"Can't {operation} {messageType.Name} in the open {scope.GetType().Name}: the in-memory transport can hold it until the transaction "
                + "commits only for a scope that reports when it commits, such as SqlServerTransactionScope.Begin(connection), or one that stages in an outbox, such as IOutbox.Begin(db).");
        }

        throw new InvalidOperationException($"Can't {operation} {messageType.Name} in the open {scope.GetType().Name}: the {name} transport doesn't join its transaction, so the "
            + $"message would go out even if the transaction rolled back. {Char.ToUpperInvariant(operation[0])}{operation[1..]} it after the commit, or stage it in the outbox "
            + "(Foundatio.EntityFrameworkCore's IOutbox.Begin(db)), which works on every transport.");
    }

    /// <summary>
    /// Sends the messages of <paramref name="batch"/> at <paramref name="indices"/>, which share a destination. Messages of
    /// the same type in one call share their headers, which are the same for each and which transports only read. With
    /// <paramref name="writer"/>, they are staged in its unit of work instead; with <paramref name="deferTo"/>, sent once
    /// its transaction commits.
    /// </summary>
    private async Task SendGroupAsync<T>(MessageDestinationKind kind, string destinationName, SendBatch<T> batch, IReadOnlyList<int> indices,
        IMessageTransport transport, IOutboxWriter? writer, TransactionalScope? deferTo, CancellationToken cancellationToken) where T : class
    {
        bool stages = writer is not null;
        var destination = kind == MessageDestinationKind.Queue ? MessageDestination.Queue(destinationName) : MessageDestination.Topic(destinationName);
        var capabilities = transport.GetCapabilities(destination);
        string operation = kind == MessageDestinationKind.Queue ? "send" : "publish";
        string system = kind == MessageDestinationKind.Queue ? _queueSystem : _topicSystem;
        var source = FoundatioDiagnostics.ActivitySource;
        using var activity = source.HasListeners() ? source.StartActivity(String.Concat(stages ? "create" : operation, " ", destinationName), ActivityKind.Producer) : null;
        var current = activity ?? Activity.Current;
        string? traceParent = current?.Id;
        string? traceState = current?.TraceStateString;

        var options = batch.Options;
        var outgoing = new List<OutgoingMessage>(indices.Count);
        MessageRoute? headersRoute = null;
        IReadOnlyDictionary<string, string>? headers = null;
        foreach (int index in indices)
        {
            var message = batch.Items[index];
            var route = _runtime.Types.GetRoute(message.GetType());
            if (!ReferenceEquals(route, headersRoute))
            {
                CheckRouting(kind, route, destinationName);
                headers = CreateHeaders(route, options?.Headers, batch.HeaderValues, traceParent, traceState);
                headersRoute = route;
            }

            byte[] body = _runtime.Serializer.SerializeToBytes<object>(message);
            string messageId = batch.Ids[index];
            string? groupKey = batch.Keys?[index].GroupKey ?? options?.GroupKey;
            string? deduplicationId = batch.Keys?[index].DeduplicationId ?? options?.DeduplicationId;
            // A dispatcher that crashes after sending sends the message again; on a transport that deduplicates, the
            // message id makes that copy a duplicate.
            if (stages && deduplicationId is null && capabilities.Deduplication)
                deduplicationId = messageId;

            if (capabilities.MaxMessageSize is { } maxSize)
            {
                long size = MessageSize.Of(messageId, body, headers!, groupKey, deduplicationId);
                if (size > maxSize)
                    throw new MessageTooLargeException($"Message {route.Name} is {size} bytes with its headers and ids, which exceeds the transport limit of {maxSize} bytes.") { Size = size, Limit = maxSize };
            }

            outgoing.Add(new OutgoingMessage
            {
                MessageId = messageId,
                Body = body,
                Headers = headers!,
                DeliverAt = batch.NativeDeliverAt,
                GroupKey = groupKey,
                DeduplicationId = deduplicationId
            });
        }

        if (activity is { IsAllDataRequested: true })
            TagProducerActivity(activity, system, stages ? "create" : "send", operation, destinationName, outgoing, headersRoute, batch.HeaderValues.CorrelationId);

        if (writer is not null)
        {
            await StageAsync(writer, destination, batch, outgoing, cancellationToken).AnyContext();
            return;
        }

        if (deferTo is not null)
        {
            DeferSend(deferTo, transport, destination, system, operation, outgoing, batch, indices);
            return;
        }

        await SendToTransportAsync(transport, destination, system, operation, outgoing, batch, indices, activity, cancellationToken).AnyContext();
    }

    /// <summary>
    /// Sends <paramref name="outgoing"/> once <paramref name="scope"/>'s transaction commits. A method of its own, so the
    /// closure is allocated only for a deferred send.
    /// </summary>
    private void DeferSend<T>(TransactionalScope scope, IMessageTransport transport, MessageDestination destination, string system, string operation, List<OutgoingMessage> outgoing,
        SendBatch<T> batch, IReadOnlyList<int> indices) where T : class
    {
        if (!scope.TryAfterCommit(() => SendToTransportAsync(transport, destination, system, operation, outgoing, batch, indices, null, CancellationToken.None)))
            throw new InvalidOperationException($"The {scope.GetType().Name} ended before the {operation} to {destination.Name}.");
    }

    /// <summary>Hands <paramref name="outgoing"/> to the transport, in batches it takes, and records the send.</summary>
    private async Task SendToTransportAsync<T>(IMessageTransport transport, MessageDestination destination, string system, string operation, List<OutgoingMessage> outgoing,
        SendBatch<T> batch, IReadOnlyList<int> indices, Activity? activity, CancellationToken cancellationToken) where T : class
    {
        var capabilities = transport.Capabilities;
        string destinationName = destination.Name;
        int batchSize = Math.Max(1, capabilities.MaxSendBatchSize);
        int sent = 0;
        try
        {
            if (outgoing.Count <= batchSize)
            {
                await transport.SendAsync(destination, outgoing, cancellationToken).AnyContext();
            }
            else
            {
                for (; sent < outgoing.Count; sent += batchSize)
                    await transport.SendAsync(destination, outgoing.GetRange(sent, Math.Min(batchSize, outgoing.Count - sent)), cancellationToken).AnyContext();
            }
        }
        catch (Exception ex)
        {
            if (ex is not MessageTooLargeException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                _runtime.Sends.OnFailed(ex);

            string errorType = ex.GetType().FullName ?? ex.GetType().Name;
            if (activity is not null)
            {
                activity.SetTag(MessagingInstruments.ErrorType, errorType);
                activity.SetErrorStatus(ex);
            }

            if (sent > 0)
                RecordSent(system, operation, destinationName, sent, null);
            RecordSent(system, operation, destinationName, outgoing.Count - sent, errorType);
            throw;
        }

        _runtime.Sends.OnSucceeded();
        RecordSent(system, operation, destinationName, outgoing.Count, null);

        if (_runtime.Observer is { } observer)
        {
            for (int i = 0; i < indices.Count; i++)
                observer.OnSent(destination, batch.Items[indices[i]], outgoing[i]);
        }
    }

    internal static void RecordSent(string system, string operation, string destinationName, int count, string? errorType)
    {
        if (!MessagingInstruments.Sent.Enabled)
            return;

        var tags = new TagList
        {
            { MessagingInstruments.System, system },
            { MessagingInstruments.OperationName, operation },
            { MessagingInstruments.DestinationName, destinationName }
        };
        if (errorType is not null)
            tags.Add(MessagingInstruments.ErrorType, errorType);

        MessagingInstruments.Sent.Add(count, tags);
    }

    /// <summary>Adds the OpenTelemetry messaging attributes to a producer span.</summary>
    private static void TagProducerActivity(Activity activity, string system, string operationType, string operation, string destinationName, List<OutgoingMessage> outgoing, MessageRoute? lastRoute, string? correlationId)
    {
        activity.SetTag(MessagingInstruments.System, system);
        activity.SetTag(MessagingInstruments.OperationType, operationType);
        activity.SetTag(MessagingInstruments.OperationName, operation);
        activity.SetTag(MessagingInstruments.DestinationName, destinationName);
        if (outgoing.Count == 1)
        {
            activity.SetTag(MessagingInstruments.MessageId, outgoing[0].MessageId);
            activity.SetTag(MessagingInstruments.MessageType, lastRoute?.Name);
        }
        else
        {
            activity.SetTag(MessagingInstruments.BatchMessageCount, outgoing.Count);
        }

        if (correlationId is not null)
            activity.SetTag(MessagingInstruments.ConversationId, correlationId);
    }

    /// <summary>Gives the messages of one destination to the open scope's outbox writer, to be sent when its unit of work commits.</summary>
    private static async Task StageAsync<T>(IOutboxWriter writer, MessageDestination destination, SendBatch<T> batch, List<OutgoingMessage> outgoing, CancellationToken cancellationToken) where T : class
    {
        string target = destination.ToString();
        var createdAt = batch.SentAt;
        var expiresAt = batch.Options?.TimeToLive is { } ttl ? createdAt.Add(ttl) : (DateTimeOffset?)null;
        var staged = new StagedMessage[outgoing.Count];
        for (int i = 0; i < outgoing.Count; i++)
        {
            var message = outgoing[i];
            staged[i] = new StagedMessage
            {
                Id = message.MessageId,
                Destination = target,
                MessageType = message.Headers[KnownHeaders.MessageType],
                Body = message.Body,
                Headers = message.Headers,
                DeliverAt = message.DeliverAt,
                ExpiresAt = expiresAt,
                GroupKey = message.GroupKey,
                DeduplicationId = message.DeduplicationId,
                CreatedAt = createdAt
            };
        }

        await writer.WriteAsync(staged, cancellationToken).AnyContext();
    }

    /// <summary>The messages of one send and what they share, so each destination's group can pick its messages by index.</summary>
    private readonly record struct SendBatch<T>(IReadOnlyList<T> Items, string[] Ids, MessageKeys[]? Keys, DeliveryOptions? Options, DateTimeOffset? NativeDeliverAt, SendHeaders HeaderValues, DateTimeOffset SentAt);

    private static string NewMessageId() => Guid.NewGuid().ToString("N");

    private Dictionary<string, string> CreateHeaders(MessageRoute route, IReadOnlyDictionary<string, string>? applicationHeaders, SendHeaders values, string? traceParent, string? traceState)
    {
        // Room for the application's headers and every header Foundatio adds, so the dictionary never grows.
        var headers = new Dictionary<string, string>((applicationHeaders?.Count ?? 0) + 8);
        if (applicationHeaders is not null)
        {
            foreach (var header in applicationHeaders)
                headers[header.Key] = header.Value;
        }

        headers[KnownHeaders.MessageType] = route.Name;
        if (_runtime.Types.GetBaseTypeNames(route.Type) is { } baseTypes)
            headers[KnownHeaders.MessageBaseTypes] = baseTypes;
        headers[KnownHeaders.SentAt] = values.SentAt;
        if (values.CorrelationId is not null)
            headers[KnownHeaders.CorrelationId] = values.CorrelationId;
        if (values.ExpiresAt is not null)
            headers[KnownHeaders.ExpiresAt] = values.ExpiresAt;
        if (values.DeliverAt is not null)
            headers[KnownHeaders.DeliverAt] = values.DeliverAt;
        if (traceParent is not null)
            headers[KnownHeaders.TraceParent] = traceParent;
        if (!String.IsNullOrEmpty(traceState))
            headers[KnownHeaders.TraceState] = traceState;

        return headers;
    }

    /// <summary>Header values that are the same for every message of one send, formatted once.</summary>
    private readonly record struct SendHeaders(string SentAt, string? ExpiresAt, string? DeliverAt, string? CorrelationId);

    /// <summary>
    /// Warns, once per message type, or with <see cref="MessagingOptions.RequireTransportCapabilities"/> throws, when a
    /// group key or deduplication id would not do on this transport what it does on one that supports it. A group key
    /// sent to a queue of a transport with <see cref="TransportCapabilities.FairGroups"/> does what it asks there, so
    /// it is only noted once, at Information, that it does not order the group.
    /// </summary>
    private void CheckUnsupportedOptions<T>(MessageDestinationKind kind, bool groupKey, bool deduplicationId, IMessageTransport transport, IReadOnlyList<T> messages,
        string? destinationOverride) where T : class
    {
        if (!IsUnsupported(transport.Capabilities, kind, groupKey, deduplicationId, out _, out _, out _))
            return;

        string transportName = transport.GetType().Name;
        foreach (var message in messages.Where(m => m is not null).DistinctBy(m => m.GetType()))
        {
            // Every destination does what the transport declares; one may do more, such as an SQS FIFO queue.
            string destinationName = GetDestinationName(kind, message, destinationOverride);
            var destination = kind == MessageDestinationKind.Queue ? MessageDestination.Queue(destinationName) : MessageDestination.Topic(destinationName);
            if (!IsUnsupported(transport.GetCapabilities(destination), kind, groupKey, deduplicationId, out bool unorderedGroup, out bool fairGroup, out bool ignoredDeduplicationId))
                continue;

            if (fairGroup && ShouldReport("fair", transportName))
            {
                _logger.LogInformation("Sending with a GroupKey to {Transport}, which uses it to share its receivers fairly between groups, not to order them: "
                    + "messages of one group may be handled concurrently and out of order", transportName);
            }

            string messageType = _runtime.Types.GetRoute(message.GetType()).Name;
            if (unorderedGroup)
            {
                if (_runtime.Options.RequireTransportCapabilities)
                {
                    throw new MessageBusException($"{messageType} was sent with a GroupKey, but {transportName} does not keep groups in order: messages of one group " +
                        "could be handled concurrently and out of order. Remove the GroupKey, or turn off MessagingOptions.RequireTransportCapabilities to send it anyway.");
                }

                if (ShouldReport("group", messageType))
                {
                    _logger.LogWarning("{MessageType} was sent with a GroupKey, but {Transport} does not keep groups in order: messages of one group may be handled " +
                        "concurrently and out of order. Set MessagingOptions.RequireTransportCapabilities to make this an error", messageType, transportName);
                }
            }

            if (ignoredDeduplicationId)
            {
                if (_runtime.Options.RequireTransportCapabilities)
                {
                    throw new MessageBusException($"{messageType} was sent with a DeduplicationId, but {transportName} does not deduplicate: a repeated send would be " +
                        "delivered again. Remove the DeduplicationId, or turn off MessagingOptions.RequireTransportCapabilities to send it anyway.");
                }

                if (ShouldReport("deduplication", messageType))
                {
                    _logger.LogWarning("{MessageType} was sent with a DeduplicationId, but {Transport} does not deduplicate: repeated sends are all delivered, " +
                        "so its handlers must be idempotent. Set MessagingOptions.RequireTransportCapabilities to make this an error", messageType, transportName);
                }
            }
        }
    }

    /// <summary>
    /// Whether a group key or deduplication id would not do what it asks on a destination with these capabilities. A group key
    /// sent to a queue with <see cref="TransportCapabilities.FairGroups"/> shares receivers fairly there, so it is reported
    /// as <paramref name="fairGroup"/> (noted once, at Information) rather than as an unordered group.
    /// </summary>
    private static bool IsUnsupported(TransportCapabilities capabilities, MessageDestinationKind kind, bool groupKey, bool deduplicationId,
        out bool unorderedGroup, out bool fairGroup, out bool ignoredDeduplicationId)
    {
        bool unordered = groupKey && !capabilities.OrderedGroups;
        fairGroup = unordered && kind == MessageDestinationKind.Queue && capabilities.FairGroups;
        unorderedGroup = unordered && !fairGroup;
        ignoredDeduplicationId = deduplicationId && !capabilities.Deduplication;
        return unordered || ignoredDeduplicationId;
    }

    /// <summary>
    /// Warns, once per message type, when a command is sent that this app only subscribes to, or an event is published
    /// that this app only consumes: the most common mix-up of <c>SendAsync</c> and <c>PublishAsync</c>. A sent message
    /// waits in a queue nothing here reads, and a published one is dropped when its topic has no subscriptions. Only
    /// this app's own handlers are known, so a mix-up between services is not detected.
    /// </summary>
    private void CheckRouting(MessageDestinationKind kind, MessageRoute route, string destinationName)
    {
        var checkedTypes = kind == MessageDestinationKind.Queue ? _checkedSends : _checkedPublishes;
        if (_handlers.Count == 0 || checkedTypes.ContainsKey(route.Type) || checkedTypes.Count >= MaxReportedMessageTypes || !checkedTypes.TryAdd(route.Type, 0))
            return;

        WarnIfMisrouted(kind, route, destinationName);
    }

    /// <summary>The first send of a type: kept apart from <see cref="CheckRouting"/> so its lambdas allocate nothing on every later send.</summary>
    private void WarnIfMisrouted(MessageDestinationKind kind, MessageRoute route, string destinationName)
    {
        if (kind == MessageDestinationKind.Queue)
        {
            if (_handlers.Any(h => h.Kind == MessageHandlerKind.Consumer && _runtime.Types.GetRoute(h.MessageType).Queue == destinationName)
                || !_handlers.Any(h => h.Kind == MessageHandlerKind.Subscriber && h.MessageType.IsAssignableFrom(route.Type)))
            {
                return;
            }

            _logger.LogWarning("{MessageType} was sent with SendAsync to queue {Queue}, which nothing in this app consumes, but this app subscribes to it with AddSubscriber. "
                + "Subscribers only receive published messages: publish events with PublishAsync, or consume the command with AddConsumer", route.Name, destinationName);
            return;
        }

        if (_handlers.Any(h => h.Kind == MessageHandlerKind.Subscriber && _runtime.Types.GetRoute(h.MessageType).Topic == destinationName)
            || _runtime.GetProcessors().Any(p => p.Source.Topic == destinationName)
            || !_handlers.Any(h => h.Kind == MessageHandlerKind.Consumer && h.MessageType.IsAssignableFrom(route.Type)))
        {
            return;
        }

        _logger.LogWarning("{MessageType} was published with PublishAsync to topic {Topic}, which nothing in this app subscribes to, but this app consumes it with AddConsumer. "
            + "Consumers only receive sent messages, and a topic with no subscriptions drops what is published to it: send commands with SendAsync, or subscribe "
            + "to the event with AddSubscriber", route.Name, destinationName);
    }

    private bool ShouldReport(string option, string messageType)
        => _reportedUnsupportedOptions.Count < MaxReportedMessageTypes && _reportedUnsupportedOptions.TryAdd(String.Concat(option, "|", messageType), 0);

    private static void ValidateApplicationHeaders(IReadOnlyDictionary<string, string> headers)
    {
        foreach (string name in ReservedHeaders)
        {
            if (headers.ContainsKey(name))
                throw new ArgumentException($"The header {name} is set by Foundatio; use a different name, or the matching option such as CorrelationId or DeliverAt.", "options");
        }
    }

    private static readonly string[] ReservedHeaders =
    [
        KnownHeaders.MessageType, KnownHeaders.MessageBaseTypes, KnownHeaders.CorrelationId, KnownHeaders.SentAt, KnownHeaders.TraceParent,
        KnownHeaders.TraceState, KnownHeaders.DeliverAt, KnownHeaders.ExpiresAt, KnownHeaders.DeadLetterReason
    ];

    private static void ValidateIdLength(string? value, string name)
    {
        if (value is not null && (value.Length == 0 || value.Length > OutgoingMessage.MaxIdLength))
            throw new ArgumentException($"{name} must be 1 to {OutgoingMessage.MaxIdLength} characters.", name);
    }
}
