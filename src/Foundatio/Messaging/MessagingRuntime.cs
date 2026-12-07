using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
using Foundatio.Monitoring;
using Foundatio.Serializer;
using Foundatio.Utility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging;

/// <summary>
/// State shared by the client and the processors of one messaging configuration. Disposing it, which the service
/// provider does, stops every processor, so they never outlive a host that was disposed without being stopped.
/// </summary>
internal sealed class MessagingRuntime : IAsyncDisposable, IDisposable
{
    private readonly List<MessageProcessor> _processors = [];
    private readonly ILogger _logger;
    private volatile ProcessingState _hostState;
    private bool _disposed;

    public MessagingRuntime(IMessageTransport transport, IMessageTransport? topicTransport, MessagingOptions options, MessageTypeRegistry types, ISerializer serializer,
        IServiceScopeFactory scopeFactory, ILoggerFactory loggerFactory, TimeProvider timeProvider, string serviceName, bool serviceNameIsDefault)
    {
        QueueTransport = transport;
        // Without ForTopics, one transport carries both.
        TopicTransport = topicTransport ?? transport;
        Options = options;
        Types = types;
        Serializer = serializer;
        ScopeFactory = scopeFactory;
        LoggerFactory = loggerFactory;
        TimeProvider = timeProvider;
        ServiceName = MessageTypeRegistry.NormalizeName(serviceName);
        ServiceNameIsDefault = serviceNameIsDefault;
        _logger = loggerFactory.CreateLogger<MessagingRuntime>();
        Sends = new OutgoingHealth("sends", timeProvider);
    }

    /// <summary>Whether the client's sends and publishes are failing, for <see cref="MessagingStatus.GetSendStatus"/>.</summary>
    public OutgoingHealth Sends { get; }

    /// <summary>Carries queues: sends, consumers, their dead letters and delays.</summary>
    public IMessageTransport QueueTransport { get; }

    /// <summary>
    /// Carries topics: publishes, subscribers of either scope, their dead letters and the legacy bus. The same as
    /// <see cref="QueueTransport"/> unless <see cref="FoundatioMessagingBuilder.ForTopics"/> chose another.
    /// </summary>
    public IMessageTransport TopicTransport { get; }

    /// <summary>
    /// The queues and durable subscriptions of registered handlers <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/>
    /// leaves out of this process, which <see cref="FoundatioMessagingBuilder.AddBacklogMetrics"/> counts too.
    /// </summary>
    public IReadOnlyList<MessageSource> LeftOutSources { get; set; } = [];

    /// <summary>The transport that carries <paramref name="source"/>: a dead-letter queue is on the transport of its source.</summary>
    public IMessageTransport GetTransport(MessageSource source) => (source.DeadLetterOf ?? source).Kind == MessageSourceKind.Queue ? QueueTransport : TopicTransport;

    /// <summary>The transport that carries sends to a <paramref name="kind"/> destination.</summary>
    public IMessageTransport GetTransport(MessageDestinationKind kind) => kind == MessageDestinationKind.Queue ? QueueTransport : TopicTransport;
    public MessagingOptions Options { get; }
    public MessageTypeRegistry Types { get; }
    public ISerializer Serializer { get; }
    public IServiceScopeFactory ScopeFactory { get; }
    public ILoggerFactory LoggerFactory { get; }
    public TimeProvider TimeProvider { get; }
    public string ServiceName { get; }

    /// <summary>True when no service name was set and <see cref="ServiceName"/> is the application name.</summary>
    public bool ServiceNameIsDefault { get; }

    /// <summary>
    /// Whether unnamed durable subscriptions may be named after a default service name. Only the in-memory transport
    /// allows it: on a broker the name is persistent state, and two services that share a default would split each
    /// other's events.
    /// </summary>
    public bool CanNameSubscriptionsByDefault => !ServiceNameIsDefault || TopicTransport is InMemoryMessageTransport;

    /// <summary>Notified of sends and settled deliveries; set by the test harness.</summary>
    public IMessagingObserver? Observer { get; init; }

    /// <summary>The legacy message bus of <c>AddLegacyMessageBus()</c>, once it is created; the test harness waits for its subscribers.</summary>
    public LegacyMessageBusAdapter? LegacyBus { get; set; }

    /// <summary>Follows every delivery for monitoring.</summary>
    public required WorkTracker Tracker { get; init; }

    /// <summary>The registered handlers this process runs: all of them, unless <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/> left some out.</summary>
    public IReadOnlyList<MessageHandlerRegistration> Handlers { get; init; } = [];

    /// <summary>Whether the hosted service is waiting for the startup gate, has started the processors, or has stopped.</summary>
    public ProcessingState HostState
    {
        get => _hostState;
        set => _hostState = value;
    }

    public MessageProcessor[] GetProcessors()
    {
        lock (_processors)
            return _processors.ToArray();
    }

    /// <summary>
    /// Makes the concrete types derived from a handled type known (see <see cref="MessageTypeRegistry.RegisterDerivedTypes"/>),
    /// so the handler gets derived messages from other services as their own types.
    /// </summary>
    public void RegisterDerivedTypes(Type messageType)
    {
        foreach (var (type, name, existing) in Types.RegisterDerivedTypes(messageType))
        {
            _logger.LogDebug("Not mapping {Type}, which derives from handled type {HandledType}, to \"{Name}\": {Existing} has that name",
                type.FullName, messageType.FullName, name, existing.FullName);
        }
    }

    public MessageSource GetSource(MessageHandlerRegistration registration)
    {
        var route = Types.GetRoute(registration.MessageType);
        if (registration.Kind == MessageHandlerKind.Consumer)
            return MessageSource.Queue(route.Queue);

        if (registration.Scope == SubscriptionScope.Instance)
            return MessageSource.InstanceSubscription(route.Topic, registration.SubscriptionName ?? ServiceName);

        if (registration.SubscriptionName is null && !CanNameSubscriptionsByDefault)
            throw HandlerRegistrationValidator.CreateMissingServiceNameException(this, [registration]);

        return MessageSource.Subscription(route.Topic, registration.SubscriptionName ?? ServiceName);
    }

    /// <summary>Creates a processor and opens its receiver. When <paramref name="retryInBackground"/> is true a failure is logged and retried.</summary>
    public async Task<MessageProcessor> StartProcessorAsync(MessageSource source, IReadOnlyList<MessageHandlerRegistration> handlers, bool retryInBackground, CancellationToken cancellationToken)
    {
        var processor = CreateProcessor(source, handlers);
        lock (_processors)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _processors.Add(processor);
        }

        try
        {
            await processor.StartAsync(cancellationToken).AnyContext();
        }
        catch (Exception ex) when (retryInBackground && !cancellationToken.IsCancellationRequested)
        {
            processor.Status.RecordFailure(ex);
            _logger.LogError(ex, "Could not start receiving from {Source}; retrying in the background", source);
            _ = Task.Run(() => RetryStartAsync(processor), CancellationToken.None);
        }
        catch
        {
            lock (_processors)
                _processors.Remove(processor);
            throw;
        }

        return processor;
    }

    public async Task StopProcessorAsync(MessageProcessor processor, CancellationToken cancellationToken = default)
    {
        lock (_processors)
            _processors.Remove(processor);

        await processor.StopAsync(Options.ShutdownTimeout, cancellationToken).AnyContext();
    }

    public Task StopAllAsync(CancellationToken cancellationToken) => StopAllAsync(Options.ShutdownTimeout, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        lock (_processors)
        {
            if (_disposed)
                return;

            _disposed = true;
        }

        await StopAllAsync(TimeSpan.Zero, CancellationToken.None).AnyContext();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private MessageProcessor CreateProcessor(MessageSource source, IReadOnlyList<MessageHandlerRegistration> handlers)
    {
        var status = new ProcessingStatusTracker(TimeProvider);
        var settings = new MessageProcessorSettings
        {
            MaxConcurrency = handlers.Max(h => h.Options.MaxConcurrency ?? Environment.ProcessorCount),
            LeaseDuration = handlers.Max(h => h.Options.LeaseDuration ?? TimeSpan.FromMinutes(1)),
            ReplaceTimeout = Options.ShutdownTimeout,
            Description = String.Join(", ", handlers.Select(h => h.HandlerName).Distinct())
        };

        return new MessageProcessor(GetTransport(source), source, settings, new MessageDispatcher(this, source, handlers, status), status, TimeProvider, LoggerFactory);
    }

    private async Task StopAllAsync(TimeSpan drainTimeout, CancellationToken cancellationToken)
    {
        MessageProcessor[] processors;
        lock (_processors)
        {
            processors = _processors.ToArray();
            _processors.Clear();
        }

        await Task.WhenAll(processors.Select(p => p.StopAsync(drainTimeout, cancellationToken))).AnyContext();
    }

    private async Task RetryStartAsync(MessageProcessor processor)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            await TimeProvider.SafeDelay(delay).AnyContext();
            lock (_processors)
            {
                if (!_processors.Contains(processor))
                    return;
            }

            try
            {
                await processor.StartAsync(CancellationToken.None).AnyContext();
                _logger.LogInformation("Started receiving from {Source}", processor.Source);
                return;
            }
            catch (Exception ex)
            {
                processor.Status.RecordFailure(ex);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromMinutes(1).Ticks));
                _logger.LogError(ex, "Could not start receiving from {Source}; retrying in {Delay}", processor.Source, delay);
            }
        }
    }
}
