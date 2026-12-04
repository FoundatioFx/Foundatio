using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Utility;

namespace Foundatio.Messaging.Outbox;

/// <summary>
/// Builds the outbox's client chain once: the application's decorators around a <see cref="MessageClient"/> that
/// stages instead of sending. Each unit of work's client tells the chain, through an async local, which writer the
/// call stages into, so stateful decorators behave as they do on the main client.
/// </summary>
internal sealed class OutboxStaging : IOutboxStaging
{
    internal const string SubscribeNotSupported = "An outbox client only sends and publishes; subscribe with the IMessageClient from the service provider.";

    private static readonly AsyncLocal<IOutboxWriter?> Writer = new();
    private readonly Lazy<IMessageClient> _chain;

    private readonly OutboxDispatcher _dispatcher;
    private readonly OutgoingPipeline? _outgoing;

    public OutboxStaging(IServiceProvider services, MessagingRegistrations registrations, OutboxDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _outgoing = services.GetService(typeof(OutgoingPipeline)) as OutgoingPipeline is { IsEmpty: false } outgoing ? outgoing : null;
        _chain = new Lazy<IMessageClient>(() =>
        {
            var runtime = (MessagingRuntime)services.GetService(typeof(MessagingRuntime))!;
            IMessageClient client = new MessageClient(runtime, registrations.Handlers, stages: true);
            foreach (var decorate in registrations.ClientDecorators)
                client = decorate(services, client);

            return client;
        });
    }

    /// <summary>The writer of the outbox call running in this async flow, or null outside one.</summary>
    public static IOutboxWriter? CurrentWriter => Writer.Value;

    public IMessageClient CreateClient(IOutboxWriter writer, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var client = new OutboxClient(_chain.Value, writer);
        return _outgoing is null ? client : new OutgoingMessageClient(client, _outgoing, services is null ? null : _outgoing.ScopeOf(services));
    }

    public void NotifyCommitted() => _dispatcher.Signal();

    private sealed class OutboxClient(IMessageClient chain, IOutboxWriter writer) : IMessageClient
    {
        public async Task<string> SendAsync<T>(T message, SendOptions? options = null, CancellationToken cancellationToken = default) where T : class
        {
            Writer.Value = writer;
            return await chain.SendAsync(message, options, cancellationToken).AnyContext();
        }

        public async Task<IReadOnlyList<string>> SendBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, SendOptions? options = null, CancellationToken cancellationToken = default) where T : class
        {
            Writer.Value = writer;
            return await chain.SendBatchAsync(messages, keys, options, cancellationToken).AnyContext();
        }

        public async Task<string> PublishAsync<T>(T message, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
        {
            Writer.Value = writer;
            return await chain.PublishAsync(message, options, cancellationToken).AnyContext();
        }

        public async Task<IReadOnlyList<string>> PublishBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, PublishOptions? options = null, CancellationToken cancellationToken = default) where T : class
        {
            Writer.Value = writer;
            return await chain.PublishBatchAsync(messages, keys, options, cancellationToken).AnyContext();
        }

        public Task<IAsyncDisposable> SubscribeAsync<T>(Func<T, IMessageContext, CancellationToken, Task> handler, SubscriptionOptions? options = null, CancellationToken cancellationToken = default) where T : class
            => throw new NotSupportedException(SubscribeNotSupported);
    }
}
