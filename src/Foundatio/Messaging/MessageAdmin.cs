using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
using Foundatio.Serializer;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging;

internal sealed class MessageAdmin : IMessageAdmin
{
    // Every receive waits long enough to be a long poll: a shorter wait is a short poll on SQS, which often comes back
    // empty while messages remain, and an empty receive ends a peek or replay.
    private static readonly TimeSpan ReceiveWait = TimeSpan.FromSeconds(1);
    // Long enough that leases of messages held while looking through many dead letters do not run out.
    private static readonly TimeSpan PeekLease = TimeSpan.FromMinutes(2);

    // How many dead letters a lookup by id holds at most.
    internal const int MaxScan = 10_000;

    // Headers that would stop a replayed message from being handled at once.
    private static readonly string[] ReplayRemovesHeaders = [KnownHeaders.DeadLetterReason, KnownHeaders.DeliverAt, KnownHeaders.ExpiresAt];

    private readonly MessagingRuntime _runtime;
    private readonly IReadOnlyList<MessageHandlerRegistration> _handlers;
    private readonly ILogger _logger;

    /// <param name="runtime">The runtime it administers.</param>
    /// <param name="handlers">This app's registered handlers, for <see cref="GetSources"/>.</param>
    public MessageAdmin(MessagingRuntime runtime, IReadOnlyList<MessageHandlerRegistration>? handlers = null)
    {
        _runtime = runtime;
        _handlers = handlers ?? [];
        _logger = runtime.LoggerFactory.CreateLogger<MessageAdmin>();
    }

    public IReadOnlyList<MessageSource> GetSources()
    {
        return _handlers
            .Where(h => h.Kind == MessageHandlerKind.Consumer || h.Scope != SubscriptionScope.Instance)
            .Select(_runtime.GetSource)
            .Distinct()
            .ToList();
    }

    public MessageSource GetQueue<T>() where T : class => GetQueue(typeof(T));

    public MessageSource GetSubscription<T>(string? name = null) where T : class => GetSubscription(typeof(T), name);

    public MessageSource GetQueue(Type messageType)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        return MessageSource.Queue(_runtime.Types.GetRoute(messageType).Queue);
    }

    public MessageSource GetSubscription(Type messageType, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        if (name is null && !_runtime.CanNameSubscriptionsByDefault)
        {
            throw new InvalidOperationException($"No service name is set, so {messageType.Name} has no default subscription on this transport. "
                + "Pass the subscription name, or set one with UseServiceName.");
        }

        return MessageSource.Subscription(_runtime.Types.GetRoute(messageType).Topic, name ?? _runtime.ServiceName);
    }

    public string GetTransportName(MessageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return MessagingInstruments.GetSystemName(_runtime.GetTransport(source));
    }

    public Task<MessageSourceAddress?> GetAddressAsync(MessageSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind == MessageSourceKind.DeadLetter)
            source = source.DeadLetterOf!;

        return source.Kind == MessageSourceKind.InstanceSubscription
            ? Task.FromResult<MessageSourceAddress?>(null)
            : _runtime.GetTransport(source).GetAddressAsync(source, cancellationToken);
    }

    public Task<MessageSourceStats?> GetStatsAsync(MessageSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind == MessageSourceKind.DeadLetter)
            throw new ArgumentException($"{source} has no counts of its own; read DeadLettered from the stats of {source.DeadLetterOf}.", nameof(source));

        return _runtime.GetTransport(source).GetStatsAsync(source, cancellationToken);
    }

    public Task<IReadOnlyList<DeadLetterMessage>> PeekDeadLettersAsync(MessageSource source, int max = 20, CancellationToken cancellationToken = default)
        => PeekDeadLettersAsync(source, 0, max, cancellationToken);

    public async Task<IReadOnlyList<DeadLetterMessage>> PeekDeadLettersAsync(MessageSource source, int skip, int max, CancellationToken cancellationToken = default)
    {
        ValidateSource(source);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        int wanted = (int)Math.Min((long)skip + max, Int32.MaxValue);

        await using var receiver = await CreateDeadLetterReceiverAsync(source, cancellationToken).AnyContext();
        var received = new List<IncomingMessage>();
        try
        {
            while (received.Count < wanted)
            {
                var batch = await receiver.ReceiveAsync(Math.Min(wanted - received.Count, GetReceiveBatchSize(_runtime.GetTransport(source))), ReceiveWait, cancellationToken).AnyContext();
                if (batch.Count == 0)
                    break;

                received.AddRange(batch);
            }

            return received.Skip(skip).Select(ToDeadLetter).ToList();
        }
        finally
        {
            await ReleaseAsync(receiver, received).AnyContext();
        }
    }

    public async Task<int> ReplayDeadLettersAsync(MessageSource source, int? max = null, CancellationToken cancellationToken = default)
    {
        ValidateSource(source);
        if (max is { } limit)
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, nameof(max));

        var transport = _runtime.GetTransport(source);
        var destination = MessageDestination.For(source);
        int batchSize = Math.Min(GetReceiveBatchSize(transport), Math.Max(1, transport.Capabilities.MaxSendBatchSize));
        int replayed = 0;

        // A replayed message that fails again is dead-lettered again while this call runs. Those are kept leased until
        // the end, so each dead letter is replayed at most once per call.
        var replayedIds = new HashSet<string>(StringComparer.Ordinal);
        var returned = new List<IncomingMessage>();

        await using var receiver = await CreateDeadLetterReceiverAsync(source, cancellationToken).AnyContext();
        try
        {
            int target = max ?? Int32.MaxValue;
            while (replayed < target)
            {
                var batch = await receiver.ReceiveAsync(Math.Min(target - replayed, batchSize), ReceiveWait, cancellationToken).AnyContext();
                if (batch.Count == 0)
                    break;

                var fresh = new List<IncomingMessage>(batch.Count);
                foreach (var message in batch)
                {
                    if (replayedIds.Add(message.MessageId))
                        fresh.Add(message);
                    else
                        returned.Add(message);
                }

                if (fresh.Count == 0)
                    continue;

                await transport.SendAsync(destination, fresh.Select(ToReplay).ToList(), cancellationToken).AnyContext();

                foreach (var message in fresh)
                    await receiver.CompleteAsync(message, CancellationToken.None).AnyContext();

                replayed += fresh.Count;
            }
        }
        finally
        {
            await ReleaseAsync(receiver, returned).AnyContext();
        }

        if (replayed > 0)
            _logger.LogInformation("Replayed {Count} dead letters to {Destination}", replayed, destination);

        return replayed;
    }

    public Task<bool> ReplayDeadLetterAsync(MessageSource source, string messageId, CancellationToken cancellationToken = default)
        => SettleDeadLetterAsync(source, messageId, replay: true, cancellationToken);

    public Task<bool> DeleteDeadLetterAsync(MessageSource source, string messageId, CancellationToken cancellationToken = default)
        => SettleDeadLetterAsync(source, messageId, replay: false, cancellationToken);

    /// <summary>
    /// Finds the first dead letter with <paramref name="messageId"/> and replays or deletes it. The dead letters before
    /// it stay leased until the end, since released ones would be received again, and are then released.
    /// </summary>
    private async Task<bool> SettleDeadLetterAsync(MessageSource source, string messageId, bool replay, CancellationToken cancellationToken)
    {
        ValidateSource(source);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        var transport = _runtime.GetTransport(source);
        if (transport.Capabilities.InOrderCompletion)
        {
            throw new MessageBusException($"{transport.GetType().Name} removes messages only in order, so it cannot {(replay ? "replay" : "delete")} one dead letter of {source} by id. "
                + "Replay or purge all of them instead.");
        }

        var held = new List<IncomingMessage>();
        await using var receiver = await CreateDeadLetterReceiverAsync(source, cancellationToken).AnyContext();
        try
        {
            while (held.Count < MaxScan)
            {
                var batch = await receiver.ReceiveAsync(Math.Min(MaxScan - held.Count, GetReceiveBatchSize(transport)), ReceiveWait, cancellationToken).AnyContext();
                if (batch.Count == 0)
                    return false;

                held.AddRange(batch);
                if (batch.FirstOrDefault(m => String.Equals(m.MessageId, messageId, StringComparison.Ordinal)) is not { } match)
                    continue;

                if (replay)
                    await transport.SendAsync(MessageDestination.For(source), [ToReplay(match)], cancellationToken).AnyContext();

                await receiver.CompleteAsync(match, CancellationToken.None).AnyContext();
                held.Remove(match);
                _logger.LogInformation(replay ? "Replayed dead letter {MessageId} to {Source}" : "Deleted dead letter {MessageId} of {Source}", messageId, source);
                return true;
            }
        }
        finally
        {
            await ReleaseAsync(receiver, held).AnyContext();
        }

        throw new MessageBusException($"Looked through the first {MaxScan} dead letters of {source} without finding message {messageId}. Replay or purge the dead letters ahead of it to reach it.");
    }

    public Task PurgeDeadLettersAsync(MessageSource source, CancellationToken cancellationToken = default)
    {
        ValidateSource(source);
        var deadLetters = MessageSource.DeadLetter(source);
        return _runtime.GetTransport(deadLetters).DeleteAsync(deadLetters, cancellationToken);
    }

    public Task DeleteAsync(MessageSource source, CancellationToken cancellationToken = default)
    {
        ValidateSource(source);
        return _runtime.GetTransport(source).DeleteAsync(source, cancellationToken);
    }

    private static int GetReceiveBatchSize(IMessageTransport transport) => Math.Max(1, transport.Capabilities.MaxReceiveBatchSize);

    private async Task ReleaseAsync(IMessageReceiver receiver, IEnumerable<IncomingMessage> messages)
    {
        foreach (var message in messages)
        {
            try
            {
                await receiver.AbandonAsync(message, TimeSpan.Zero, CancellationToken.None).AnyContext();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not release dead letter {MessageId}; the transport will release it", message.MessageId);
            }
        }
    }

    private Task<IMessageReceiver> CreateDeadLetterReceiverAsync(MessageSource source, CancellationToken cancellationToken)
    {
        var deadLetters = MessageSource.DeadLetter(source);
        var transport = _runtime.GetTransport(deadLetters);
        var lease = transport.Capabilities.MaxLeaseDuration is { } maxLease && maxLease < PeekLease ? maxLease : PeekLease;
        return transport.CreateReceiverAsync(deadLetters, new ReceiverOptions { LeaseDuration = lease }, cancellationToken);
    }

    /// <summary>The message to send back to the source a dead letter came from, without what would stop it being handled at once.</summary>
    private static OutgoingMessage ToReplay(IncomingMessage message) => new()
    {
        MessageId = message.MessageId,
        Body = message.Body,
        Headers = message.Headers.Where(h => !ReplayRemovesHeaders.Contains(h.Key, StringComparer.Ordinal)).ToDictionary(h => h.Key, h => h.Value),
        GroupKey = message.GroupKey
    };

    private DeadLetterMessage ToDeadLetter(IncomingMessage message)
    {
        string messageType = message.Headers.GetValueOrDefault(KnownHeaders.MessageType) ?? String.Empty;
        return new DeadLetterMessage
        {
            MessageId = message.MessageId,
            MessageType = messageType,
            Reason = message.Headers.GetValueOrDefault(KnownHeaders.DeadLetterReason),
            CorrelationId = message.Headers.GetValueOrDefault(KnownHeaders.CorrelationId),
            GroupKey = message.GroupKey,
            SentAt = message.Headers.TryGetValue(KnownHeaders.SentAt, out string? sentAt)
                && DateTimeOffset.TryParse(sentAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sent) ? sent : null,
            DeadLetteredAt = message.EnqueuedAt,
            Headers = message.Headers,
            Body = message.Body,
            Message = TryDeserialize(message, messageType)
        };
    }

    private object? TryDeserialize(IncomingMessage message, string messageType)
    {
        if (!_runtime.Types.TryGetType(message.Headers, out var type))
            return null;

        try
        {
            return _runtime.Serializer.Deserialize(message.Body, type);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not deserialize dead letter {MessageId} as {MessageType}", message.MessageId, messageType);
            return null;
        }
    }

    private static void ValidateSource(MessageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind is not (MessageSourceKind.Queue or MessageSourceKind.Subscription))
            throw new ArgumentException($"Only queues and durable subscriptions have dead letters; {source} is a {source.Kind} source.", nameof(source));
    }
}
