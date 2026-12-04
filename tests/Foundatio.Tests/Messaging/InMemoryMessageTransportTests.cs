using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Foundatio.Tests.Messaging;

public class InMemoryMessageTransportTests(ITestOutputHelper output) : MessageTransportTestsBase(output)
{
    /// <summary>The capabilities to emulate, or null for the default transport, which supports everything.</summary>
    protected virtual TransportCapabilities? EmulatedCapabilities => null;

    protected override IMessageTransport CreateTransport() => EmulatedCapabilities is { } capabilities ? new InMemoryMessageTransport(capabilities) : new InMemoryMessageTransport();

    [Fact]
    public async Task GetStats_OldestQueuedAt_CountsFromWhenTheOldestQueuedMessageBecameReady()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var transport = new InMemoryMessageTransport(time);
        IMessageTransport broker = transport;
        var source = MessageSource.Queue("oldest");
        var sentAt = time.GetUtcNow();
        await broker.SendAsync(MessageDestination.Queue(source.Name), [Message("first", "id-first")], TestCancellationToken);
        time.Advance(TimeSpan.FromSeconds(10));
        await broker.SendAsync(MessageDestination.Queue(source.Name), [Message("second", "id-second"), Message("later", "id-later") with { DeliverAt = time.GetUtcNow().AddMinutes(1) }], TestCancellationToken);

        // Act
        var queued = await broker.GetStatsAsync(source, TestCancellationToken);
        await using var receiver = await broker.CreateReceiverAsync(source, new ReceiverOptions(), TestCancellationToken);
        var first = Assert.Single(await receiver.ReceiveAsync(1, TimeSpan.Zero, TestCancellationToken));
        var afterReceive = await broker.GetStatsAsync(source, TestCancellationToken);
        time.Advance(TimeSpan.FromSeconds(5));
        await receiver.AbandonAsync(first, TimeSpan.FromSeconds(30), TestCancellationToken);
        time.Advance(TimeSpan.FromMinutes(2));
        var afterRetry = await broker.GetStatsAsync(source, TestCancellationToken);

        // Assert
        Assert.Equal(sentAt, queued!.OldestQueuedAt);
        Assert.Equal(sentAt.AddSeconds(10), afterReceive!.OldestQueuedAt);
        Assert.Equal(3, afterRetry!.Queued);
        Assert.Equal(sentAt.AddSeconds(10), afterRetry.OldestQueuedAt);
    }

    /// <summary>Separate in-memory transports share nothing, so another process shares this test's instance instead.</summary>
    protected override IMessageTransport CreatePeerTransport() => new ProcessView(Transport);

    /// <summary>One process's view of a shared transport: disposing it closes only the receivers it opened.</summary>
    private sealed class ProcessView(IMessageTransport broker) : IMessageTransport
    {
        private readonly ConcurrentDictionary<IMessageReceiver, byte> _receivers = new();
        private int _disposed;

        public TransportCapabilities Capabilities => broker.Capabilities;

        public Task SendAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return broker.SendAsync(destination, messages, cancellationToken);
        }

        public async Task<IMessageReceiver> CreateReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var receiver = await broker.CreateReceiverAsync(source, options, cancellationToken);
            _receivers.TryAdd(receiver, 0);
            return receiver;
        }

        public Task<MessageSourceStats?> GetStatsAsync(MessageSource source, CancellationToken cancellationToken = default) => broker.GetStatsAsync(source, cancellationToken);

        public Task DeleteAsync(MessageSource source, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return broker.DeleteAsync(source, cancellationToken);
        }

        public Task EnsureSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return broker.EnsureSubscriptionAsync(subscription, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            foreach (var receiver in _receivers.Keys)
                await receiver.DisposeAsync();
        }

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
    }
}
