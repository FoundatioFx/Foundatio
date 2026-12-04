using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using RabbitMQ.Client.Exceptions;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// Reads a source's counts: queued and dead-lettered messages from passive declares on a channel of its own (a declare
/// of a queue that does not exist closes the channel it was sent on), which count what is in the queue now, and, with a
/// management endpoint, unacknowledged messages from the management API, whose counts lag by its statistics interval and
/// whose details of the source's queue it also hands to the delay inspector.
/// </summary>
internal sealed class RabbitMQSourceStatsReader : IAsyncDisposable
{
    private readonly RabbitMQChannelSlot _channel;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly RabbitMQManagementClient? _management;
    private readonly RabbitMQDelayInspector? _inspector;

    public RabbitMQSourceStatsReader(RabbitMQMessageTransport transport, RabbitMQManagementClient? management, RabbitMQDelayInspector? inspector)
    {
        _channel = new RabbitMQChannelSlot(async ct => await (await transport.GetConnectionAsync(consumer: false, ct).AnyContext()).CreateChannelAsync(cancellationToken: ct).AnyContext());
        _management = management;
        _inspector = inspector;
    }

    public async Task<MessageSourceStats?> GetAsync(MessageSource source, string queue, string deadLetterQueue, CancellationToken cancellationToken)
    {
        // Passive declares count what is in the queue now; the management API's counts lag by its statistics interval,
        // so it is asked only for what passive declares cannot tell.
        var inFlight = _management is not null ? CountUnacknowledgedAsync(queue, cancellationToken) : Task.FromResult<long?>(null);
        var ready = CountReadyAsync(queue, deadLetterQueue, cancellationToken);
        await Task.WhenAll(inFlight, ready).AnyContext();

        var (queued, deadLettered) = await ready.AnyContext();
        return new MessageSourceStats
        {
            Source = source,
            Queued = queued,
            InFlight = await inFlight.AnyContext(),
            DeadLettered = deadLettered
        };
    }

    public ValueTask DisposeAsync() => _channel.DisposeAsync();

    private async Task<(long Queue, long DeadLetterQueue)> CountReadyAsync(string queue, string deadLetterQueue, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).AnyContext();
        try
        {
            return (await CountReadyAsync(queue, cancellationToken).AnyContext(), await CountReadyAsync(deadLetterQueue, cancellationToken).AnyContext());
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<long> CountReadyAsync(string queue, CancellationToken cancellationToken)
    {
        try
        {
            var channel = await _channel.GetAsync(cancellationToken).AnyContext();
            return (await channel.QueueDeclarePassiveAsync(queue, cancellationToken).AnyContext()).MessageCount;
        }
        catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404)
        {
            return 0;
        }
        catch (Exception ex) when (ex is OperationInterruptedException or AlreadyClosedException)
        {
            throw new MessageBusException($"Could not count the messages in {queue}: {ex.Message}", ex);
        }
    }

    private async Task<long?> CountUnacknowledgedAsync(string queue, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await _management!.GetQueueAsync(queue, cancellationToken).AnyContext();
            if (document is null)
                return 0;

            _inspector?.InspectTarget(queue, document.RootElement);

            // A queue that was just declared has no statistics until the broker's next collection.
            return GetCount(document.RootElement, "messages_unacknowledged");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MessageBusException($"Could not read the counts of {queue} from the RabbitMQ management API: {ex.Message}", ex);
        }
    }

    private static long GetCount(JsonElement queue, string property)
    {
        return queue.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long count) ? count : 0;
    }
}
