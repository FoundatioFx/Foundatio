using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Foundatio.Messaging.Outbox;
using Foundatio.Messaging.Transport;
using Foundatio.Testing;
using Foundatio.Utility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging;

/// <summary>Configures Foundatio messaging. Every call to <c>AddFoundatioMessaging</c> adds to the same configuration.</summary>
public sealed class FoundatioMessagingBuilder
{
    private readonly MessagingRegistrations _registrations;
    private readonly bool _forTopics;
    private bool _transportChosen;

    internal FoundatioMessagingBuilder(IServiceCollection services, MessagingRegistrations registrations, bool forTopics = false)
    {
        Services = services;
        _registrations = registrations;
        _forTopics = forTopics;
    }

    /// <summary>The service collection being configured, for provider extensions that register their own services.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Uses a process-local transport, on <see cref="MessagingOptions.TimeProvider"/>. Messages are lost when the process stops.</summary>
    public FoundatioMessagingBuilder UseInMemory()
    {
        return UseTransport(sp => new InMemoryMessageTransport(MessagingOptions.ResolveTimeProvider(sp)));
    }

    /// <summary>Uses a transport you create and dispose yourself, for example one shared by several hosts in a test.</summary>
    /// <remarks>Ignored when <c>AddFoundatioTestHarness()</c> is registered, before or after this call: the harness owns the transport.</remarks>
    public FoundatioMessagingBuilder UseTransport(IMessageTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transportChosen = true;
        if (TestHarnessRegistration.IsRegistered(Services))
            return this;

        if (_forTopics)
        {
            Services.RemoveAll<TopicTransportRegistration>();
            Services.AddSingleton(new TopicTransportRegistration(transport));
            return this;
        }

        Services.RemoveAll<IMessageTransport>();
        Services.AddSingleton(transport);
        return this;
    }

    /// <summary>Uses a transport created, and disposed, by the service provider.</summary>
    /// <remarks>Ignored when <c>AddFoundatioTestHarness()</c> is registered, before or after this call: the harness owns the transport.</remarks>
    public FoundatioMessagingBuilder UseTransport(Func<IServiceProvider, IMessageTransport> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _transportChosen = true;
        if (TestHarnessRegistration.IsRegistered(Services))
            return this;

        if (_forTopics)
        {
            // Created by the service provider, so the provider disposes it, and with it the transport.
            Services.ReplaceSingleton(sp => new TopicTransportRegistration(factory(sp), sp.GetService<ILoggerFactory>()?.CreateLogger<TopicTransportRegistration>()));
            return this;
        }

        Services.ReplaceSingleton(factory);
        return this;
    }

    /// <summary>
    /// Puts topics on a transport of their own: every publish, every subscriber (service and instance scope), their
    /// dead letters, and the legacy <see cref="IMessageBus"/> of <see cref="AddLegacyMessageBus"/>. Queues (sends,
    /// consumers, their dead letters and delays) stay on the transport this builder uses. Choose the topics' transport
    /// inside <paramref name="configure"/> with the same calls, for example <c>UseRedis()</c>; handlers and settings
    /// belong outside it.
    /// </summary>
    /// <remarks>
    /// For example, queues on Azure Storage Queues, which are durable and cheap but poll, and events on Redis, which
    /// pushes them. Each transport is created and disposed like the one <see cref="UseTransport(Func{IServiceProvider, IMessageTransport})"/>
    /// registers. Ignored when <c>AddFoundatioTestHarness()</c> is registered, before or after this call: the harness
    /// transport carries both queues and topics.
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m
    ///     .UseAzureStorageQueues(storageConnectionString)
    ///     .ForTopics(t => t.UseRedis())
    ///     .AddConsumer&lt;SendReceiptHandler&gt;()
    ///     .AddSubscriber&lt;OrderPlacedHandler&gt;());
    /// </code>
    /// </example>
    /// <exception cref="ArgumentException"><paramref name="configure"/> chose no transport.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="configure"/> registered a handler or changed a setting, which belong outside it.</exception>
    public FoundatioMessagingBuilder ForTopics(Action<FoundatioMessagingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ThrowIfForTopics();

        var topics = new FoundatioMessagingBuilder(Services, _registrations, forTopics: true);
        configure(topics);
        if (!topics._transportChosen)
            throw new ArgumentException("Choose the topics' transport inside ForTopics, for example ForTopics(t => t.UseRedis()).", nameof(configure));

        return this;
    }

    /// <summary>
    /// Names this service's durable subscriptions; see <see cref="MessagingOptions.ServiceName"/>. Required for
    /// service-scoped subscribers on any transport but the in-memory one.
    /// </summary>
    public FoundatioMessagingBuilder UseServiceName(string serviceName)
    {
        ThrowIfForTopics();
        MessageTypeRegistry.ValidateName(serviceName, nameof(serviceName));
        return Configure(o => o.ServiceName = serviceName);
    }

    /// <summary>
    /// Wraps the <see cref="IMessageClient"/> the service provider gives out, so handlers, endpoints and jobs that
    /// resolve it get <paramref name="decorate"/>'s client, for example a <see cref="MessageClientDecorator"/> that
    /// fails a publish in a test. Each call wraps the client the calls before it made. The test harness records what
    /// reaches the inner client, so a send the decorator fails is not recorded. The legacy <see cref="IMessageBus"/> of
    /// <see cref="AddLegacyMessageBus"/> does not go through it. A decorator is created once, from the root service
    /// provider; to change what every send carries from the caller's scoped services, such as a tenant header, use
    /// <see cref="UseOutgoingMiddleware{TMiddleware}"/>.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m.DecorateClient(inner => new FailFirstPublish(inner)));
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder DecorateClient(Func<IMessageClient, IMessageClient> decorate)
    {
        ThrowIfForTopics();
        ArgumentNullException.ThrowIfNull(decorate);
        _registrations.ClientDecorators.Add((_, inner) => decorate(inner) ?? throw new InvalidOperationException("A DecorateClient callback returned null."));
        return this;
    }

    /// <summary>
    /// Wraps the <see cref="IMessageClient"/> the service provider gives out in a <typeparamref name="TDecorator"/>,
    /// created with the client it wraps and its other constructor arguments from the service provider; see
    /// <see cref="DecorateClient(Func{IMessageClient, IMessageClient})"/>.
    /// </summary>
    public FoundatioMessagingBuilder DecorateClient<TDecorator>() where TDecorator : class, IMessageClient
    {
        ThrowIfForTopics();
        _registrations.ClientDecorators.Add((services, inner) => ActivatorUtilities.CreateInstance<TDecorator>(services, inner));
        return this;
    }

    /// <summary>
    /// Runs <typeparamref name="TMiddleware"/> around every message handler, for each delivery, and around each
    /// <see cref="IDeadLetterHandler{T}"/> call, resolved from the handler's DI scope; see <see cref="IMessageMiddleware"/>.
    /// Middleware added first runs outermost. The sending side is <see cref="UseOutgoingMiddleware{TMiddleware}"/>.
    /// </summary>
    /// <remarks>
    /// <typeparamref name="TMiddleware"/> is registered as a scoped service unless the app registered it, so
    /// <c>ValidateOnBuild</c> reports a missing dependency when the host is built.
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m.UseMiddleware&lt;TenantMiddleware&gt;().AddConsumer&lt;SendReceiptHandler&gt;());
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder UseMiddleware<TMiddleware>() where TMiddleware : class, IMessageMiddleware
    {
        ThrowIfForTopics();
        Services.TryAddScoped<TMiddleware>();
        _registrations.Middleware.Add(static services => ActivatorUtilities.GetServiceOrCreateInstance<TMiddleware>(services));
        return this;
    }

    /// <summary>
    /// Runs <paramref name="middleware"/> around every message handler, for each delivery, and around each
    /// <see cref="IDeadLetterHandler{T}"/> call; see <see cref="IMessageMiddleware"/>. Middleware added first runs outermost.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m.UseMiddleware(async (message, context, next, cancellationToken) =>
    /// {
    ///     using var scope = logger.BeginScope(new Dictionary&lt;string, object?&gt; { ["tracking.id"] = context.Headers.GetValueOrDefault("tracking-id") });
    ///     await next();
    /// }));
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder UseMiddleware(Func<object, IMessageContext, Func<Task>, CancellationToken, Task> middleware)
    {
        ThrowIfForTopics();
        ArgumentNullException.ThrowIfNull(middleware);
        var instance = new DelegateMessageMiddleware(middleware);
        _registrations.Middleware.Add(_ => instance);
        return this;
    }

    private sealed class DelegateMessageMiddleware(Func<object, IMessageContext, Func<Task>, CancellationToken, Task> middleware) : IMessageMiddleware
    {
        public Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken cancellationToken)
            => middleware(message, context, next, cancellationToken);
    }

    /// <summary>
    /// Runs <typeparamref name="TMiddleware"/> around every send and publish this app makes, outbox staging included,
    /// and every job it enqueues, resolved from the caller's DI scope; see <see cref="IOutgoingMiddleware"/>. It is the
    /// sending side of <see cref="UseMiddleware{TMiddleware}"/>, for example to stamp a tenant id that a message or job
    /// middleware restores. Register it once, here or on the jobs builder; middleware added first runs outermost.
    /// </summary>
    /// <remarks>
    /// <typeparamref name="TMiddleware"/> is registered as a scoped service unless the app registered it. A type added
    /// again, through either builder, is ignored.
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m.UseOutgoingMiddleware&lt;TenantHeaderMiddleware&gt;().UseMiddleware&lt;TenantMiddleware&gt;());
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder UseOutgoingMiddleware<TMiddleware>() where TMiddleware : class, IOutgoingMiddleware
    {
        ThrowIfForTopics();
        OutgoingMiddlewareRegistrations.GetOrAdd(Services).Add<TMiddleware>(Services);
        return this;
    }

    /// <summary>
    /// Runs <paramref name="middleware"/> around every send and publish this app makes, outbox staging included, and
    /// every job it enqueues; see <see cref="IOutgoingMiddleware"/>. It reads the caller's scoped services from
    /// <see cref="OutgoingContext.Services"/>. Middleware added first runs outermost.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m.UseOutgoingMiddleware((context, next, cancellationToken) =>
    /// {
    ///     if (context.Services.GetRequiredService&lt;TenantContext&gt;().TenantId is { } tenantId)
    ///         context.Headers.TryAdd("tenant-id", tenantId);
    ///
    ///     return next();
    /// }));
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder UseOutgoingMiddleware(Func<OutgoingContext, Func<Task>, CancellationToken, Task> middleware)
    {
        ThrowIfForTopics();
        ArgumentNullException.ThrowIfNull(middleware);
        OutgoingMiddlewareRegistrations.GetOrAdd(Services).Add(middleware);
        return this;
    }

    /// <summary>
    /// Changes <see cref="MessagingOptions"/>. The same as <c>services.Configure&lt;MessagingOptions&gt;(configure)</c>:
    /// callbacks from both, and options bound from configuration, run in the order they were added when messaging is
    /// first resolved.
    /// </summary>
    public FoundatioMessagingBuilder Configure(Action<MessagingOptions> configure)
    {
        ThrowIfForTopics();
        ArgumentNullException.ThrowIfNull(configure);
        Services.Configure(configure);
        return this;
    }

    /// <summary>
    /// Publishes the backlog of this process's queues and durable subscriptions as OpenTelemetry gauges on the
    /// <c>Foundatio</c> meter, for dashboards, alerts and autoscalers such as KEDA: <c>foundatio.messaging.source.messages</c>
    /// by <c>foundatio.message.state</c> (<c>queued</c>, <c>delayed</c>, <c>in_flight</c>, <c>dead_lettered</c>), and
    /// <c>foundatio.messaging.source.oldest_age</c>, how long the longest-waiting queued message has waited, where the
    /// transport can tell. Off unless added.
    /// </summary>
    /// <remarks>
    /// Counts the sources of this process's handlers, those of the handlers <see cref="RunHandlersWhere"/> leaves out,
    /// and those <paramref name="configure"/> adds, such as queues this process only sends to, every <see cref="BacklogMetricsOptions.Interval"/> while the host runs, with
    /// <see cref="IMessageAdmin.GetStatsAsync"/>; a gauge reports the latest counts. Every process that adds it reports
    /// the same counts of a shared source, so aggregate them with <c>max</c>, not <c>sum</c>. A source whose count
    /// fails is logged as a warning and reports nothing until its next count.
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m
    ///     .UseRedis(connection)
    ///     .AddConsumer&lt;SendReceiptHandler&gt;()
    ///     .AddBacklogMetrics(b => b.AddQueue&lt;ExportReport&gt;()));   // sent here, handled by another deployment
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder AddBacklogMetrics(Action<BacklogMetricsOptions>? configure = null)
    {
        ThrowIfForTopics();
        Services.AddOptions<BacklogMetricsOptions>();
        if (configure is not null)
            Services.Configure(configure);
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, BacklogMetrics>());
        return this;
    }

    /// <summary>
    /// Adds a transactional outbox: messages sent and published through it are stored in the application's database
    /// transaction, with the change that caused them, and sent by a dispatcher once the transaction commits. Outbox
    /// packages call it, such as Foundatio.EntityFrameworkCore's <c>UseOutbox&lt;TContext&gt;()</c>; applications use theirs.
    /// </summary>
    /// <remarks>
    /// Registers <see cref="IOutboxStaging"/>, which the package uses to give the application a client per unit of
    /// work and to wake the dispatcher after a commit, and the dispatcher, which runs in every process that adds the outbox, after the startup gate opens. It
    /// claims committed messages from <paramref name="store"/>, sends each with the id, headers, correlation id, trace
    /// context, delivery time and group key it was staged with, and completes it; a failed send is retried with backoff,
    /// and a message the transport can never take is parked. A dispatcher that crashes after a send sends the message
    /// again with the same id, so handlers must tolerate duplicates, as they already must. Messages are not sent in any
    /// particular order. The dispatcher's state is reported by <see cref="MessagingStatus"/>, and its pending and parked
    /// counts by <see cref="AddBacklogMetrics"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">An outbox was already added.</exception>
    public FoundatioMessagingBuilder UseOutbox(Func<IServiceProvider, IOutboxStore> store, Action<OutboxOptions>? configure = null)
    {
        ThrowIfForTopics();
        ArgumentNullException.ThrowIfNull(store);
        if (Services.Any(d => d.ServiceType == typeof(OutboxDispatcher)))
            throw new InvalidOperationException("An outbox was already added; an app has one outbox.");

        Services.AddOptions<OutboxOptions>();
        if (configure is not null)
            Services.Configure(configure);

        var registrations = _registrations;
        Services.AddSingleton(sp => new OutboxDispatcher(
            store(sp) ?? throw new InvalidOperationException("The outbox store factory returned null."),
            sp.GetRequiredService<MessagingRuntime>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OutboxOptions>>().Value,
            sp.GetService<IStartupGate>()));
        Services.AddSingleton<IOutboxStaging>(sp => new OutboxStaging(sp, registrations, sp.GetRequiredService<OutboxDispatcher>()));
        Services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => sp.GetRequiredService<OutboxDispatcher>());
        return this;
    }

    /// <summary>
    /// Also provides the original <see cref="IMessageBus"/>, <see cref="IMessagePublisher"/> and <see cref="IMessageSubscriber"/>
    /// on the topics' transport (see <see cref="ForTopics"/>), so existing code, including <c>HybridCacheClient</c> and <c>CacheLockProvider</c>, keeps working.
    /// Every running instance receives every message, as before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It does not talk to the original buses, such as <c>RedisMessageBus</c>, so every process that shares a bus must
    /// switch to it in the same deployment.
    /// </para>
    /// <para>
    /// It shares the message types <see cref="IMessageClient"/> knows, those mapped with <see cref="MapMessage{T}"/>,
    /// marked with <see cref="MessageAttribute"/>, or handled by a registered handler: <see cref="IMessagePublisher.PublishAsync"/>
    /// of one also reaches its v2 subscribers (registered or <see cref="IEventSubscriber"/>), and <see cref="IMessageClient.PublishAsync{T}"/>
    /// of one also reaches its <see cref="IMessageSubscriber.SubscribeAsync{T}"/> subscribers, each once. Other types
    /// stay on the legacy bus. Between services, each one must know the type.
    /// </para>
    /// <para>
    /// Such a publish is sent twice, to the legacy topic and to the type's topic. To send it once, to the type's topic,
    /// add the type to <see cref="LegacyMessageBusOptions.MigratedMessageTypes"/> in every process that shares the bus.
    /// </para>
    /// </remarks>
    public FoundatioMessagingBuilder AddLegacyMessageBus(Action<LegacyMessageBusOptions>? configure = null)
    {
        ThrowIfForTopics();
        Services.ReplaceSingleton<IMessageBus>(sp =>
        {
            var options = new LegacyMessageBusOptions();
            if (sp.GetService<Foundatio.Serializer.ISerializer>() is { } serializer)
                options.Serializer = serializer;
            options.TimeProvider = MessagingOptions.ResolveTimeProvider(sp);
            if (sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>() is { } loggerFactory)
                options.LoggerFactory = loggerFactory;
            configure?.Invoke(options);
            return new LegacyMessageBusAdapter(sp.GetRequiredService<MessagingRuntime>(), options);
        });
        Services.ReplaceSingleton<IMessagePublisher>(sp => sp.GetRequiredService<IMessageBus>());
        Services.ReplaceSingleton<IMessageSubscriber>(sp => sp.GetRequiredService<IMessageBus>());
        return this;
    }

    /// <summary>
    /// Names and routes every message type that doesn't name itself with <see cref="MapMessage{T}"/> or
    /// <see cref="MessageAttribute"/>, for example after its module, so moving a class doesn't rename its queue and
    /// strand the messages in it. Set the same conventions in every service that shares the types. Each call changes the
    /// same <see cref="MessageConventions"/>.
    /// </summary>
    /// <example>
    /// <code>
    /// m.UseMessageConventions(c => c.Name = type => $"{type.Namespace!.Split('.')[1].ToLowerInvariant()}.{type.Name}");
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder UseMessageConventions(Action<MessageConventions> configure)
    {
        ThrowIfForTopics();
        ArgumentNullException.ThrowIfNull(configure);
        configure(_registrations.Conventions ??= new MessageConventions());
        return this;
    }

    /// <summary>
    /// Gives <typeparamref name="T"/> a stable wire name, and optionally its queue, its topic, and whether it is a
    /// command or an event. Same as <see cref="MessageAttribute"/>, and wins over it: what this call leaves unset
    /// still comes from the type's attribute, then from <see cref="UseMessageConventions"/>, so renaming a type with
    /// it keeps the queue, topic and kind its attribute declares.
    /// </summary>
    public FoundatioMessagingBuilder MapMessage<T>(string name, string? queue = null, string? topic = null, MessageKind kind = MessageKind.Unspecified) where T : class
        => MapMessage(typeof(T), name, queue, topic, kind);

    /// <summary>Like <see cref="MapMessage{T}"/>, for a message type found at runtime, for example by scanning assemblies.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="messageType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="messageType"/> is a value type or an open generic type, or a name is not valid.</exception>
    public FoundatioMessagingBuilder MapMessage(Type messageType, string name, string? queue = null, string? topic = null, MessageKind kind = MessageKind.Unspecified)
    {
        ThrowIfForTopics();
        ValidateMessageType(messageType);
        MessageTypeRegistry.ValidateName(name, nameof(name));
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Pass MessageKind.Command, Event or Unspecified.");

        _registrations.Maps.Add((messageType, name, queue, topic, kind));
        return this;
    }

    /// <summary>
    /// Creates the durable subscription <paramref name="subscription"/> to <typeparamref name="T"/>'s topic when the
    /// host starts, without receiving from it, so events this process publishes before that service first starts wait
    /// for it instead of being dropped. For a producer whose subscribers may start after it: a first deployment, a
    /// rolling deploy, or a worker that scales from zero.
    /// </summary>
    /// <param name="subscription">
    /// The subscribing service's name, as it passes to <see cref="UseServiceName"/>, or the subscriber's
    /// <see cref="SubscriptionOptions.Name"/> when it sets one.
    /// </param>
    /// <remarks>
    /// The subscription is created on the topics' transport (see <see cref="ForTopics"/>) through the provider SPI, so
    /// it works on every transport, and creating one that exists changes nothing. Map <typeparamref name="T"/> the way
    /// the subscriber does, so both use the same topic. A subscription is durable state: one no service ever
    /// receives from keeps the copies it gets until you delete it with <see cref="IMessageAdmin.DeleteAsync"/>, or
    /// until the broker's retention removes them: Kafka deletes records after the topic's <c>retention.ms</c> and
    /// forgets an empty group's offsets after <c>offsets.retention.minutes</c> (7 days by default), after which the
    /// next start provisions it again at the end of the topic; SQS expires messages after the queue's
    /// <c>MessageRetentionPeriod</c>, and Service Bus after the subscription's time to live. If the broker can't be
    /// reached at start, the error is logged and creating it is retried in the background.
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m
    ///     .UseRedis(connectionString)
    ///     .UseServiceName("web")
    ///     .ProvisionSubscription&lt;OrderPlaced&gt;("billing")
    ///     .ProvisionSubscription&lt;OrderPlaced&gt;("shipping"));
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder ProvisionSubscription<T>(string subscription) where T : class => ProvisionSubscription(typeof(T), subscription);

    /// <summary>Like <see cref="ProvisionSubscription{T}"/>, for a message type found at runtime, for example by scanning assemblies.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="messageType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="messageType"/> is a value type or an open generic type, or <paramref name="subscription"/> is not a valid name.</exception>
    public FoundatioMessagingBuilder ProvisionSubscription(Type messageType, string subscription)
    {
        ThrowIfForTopics();
        ValidateMessageType(messageType);
        MessageTypeRegistry.ValidateName(subscription, nameof(subscription));
        var entry = (messageType, MessageTypeRegistry.NormalizeName(subscription));
        if (!_registrations.ProvisionedSubscriptions.Contains(entry))
            _registrations.ProvisionedSubscriptions.Add(entry);

        return this;
    }

    /// <summary>
    /// Handles messages sent with <see cref="IMessageClient.SendAsync{T}"/> for every <see cref="IMessageHandler{T}"/>
    /// that <typeparamref name="THandler"/> implements. Replicas compete, so each message is handled once.
    /// </summary>
    /// <remarks>
    /// Consumers of message types routed to the same queue share its deliveries, so they must set the same
    /// <see cref="HandlerOptions"/>, or the host fails to start.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="options"/> is a <see cref="SubscriptionOptions"/> that sets a Name or Scope, which consumers do not have.</exception>
    public FoundatioMessagingBuilder AddConsumer<THandler>(HandlerOptions? options = null) where THandler : class => AddConsumer(typeof(THandler), options);

    /// <summary>
    /// Like <see cref="AddConsumer{THandler}(HandlerOptions?)"/>, for a handler class found at runtime, for example by
    /// scanning assemblies.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="handlerType"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="handlerType"/> is not a concrete, closed class that implements <see cref="IMessageHandler{T}"/>, or
    /// <paramref name="options"/> is a <see cref="SubscriptionOptions"/> that sets a Name or Scope.
    /// </exception>
    public FoundatioMessagingBuilder AddConsumer(Type handlerType, HandlerOptions? options = null)
    {
        ValidateHandlerType(handlerType);
        return AddHandlers(MessageHandlerRegistration.ForHandlerType(handlerType, MessageHandlerKind.Consumer, ValidateConsumer(options)).ToList(), handlerType);
    }

    /// <summary>
    /// Like <see cref="AddConsumer{THandler}(HandlerOptions?)"/>, with options created from the app's services when
    /// the host starts, for example from configuration bound with <c>IOptions&lt;T&gt;</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// m.AddConsumer&lt;SendReceiptHandler&gt;(sp => new HandlerOptions { RetryPolicy = sp.GetRequiredService&lt;IOptions&lt;AppOptions&gt;&gt;().Value.ReceiptRetries });
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder AddConsumer<THandler>(Func<IServiceProvider, HandlerOptions> options) where THandler : class => AddConsumer(typeof(THandler), options);

    /// <summary>
    /// Like <see cref="AddConsumer{THandler}(Func{IServiceProvider, HandlerOptions})"/>, for a handler class found at
    /// runtime; see <see cref="AddConsumer(Type, HandlerOptions?)"/>.
    /// </summary>
    public FoundatioMessagingBuilder AddConsumer(Type handlerType, Func<IServiceProvider, HandlerOptions> options)
    {
        ValidateHandlerType(handlerType);
        ArgumentNullException.ThrowIfNull(options);
        return AddHandlers(MessageHandlerRegistration.ForHandlerType(handlerType, MessageHandlerKind.Consumer, new HandlerOptions(), options).ToList(), handlerType);
    }

    /// <summary>
    /// Like <see cref="AddConsumer{THandler}(HandlerOptions?)"/>, for only <typeparamref name="TMessage"/> of the message
    /// types <typeparamref name="THandler"/> handles: for a class that handles a command and also subscribes to an event,
    /// so the event gets no queue and the command no subscription.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="options"/> is a <see cref="SubscriptionOptions"/> that sets a Name or Scope, which consumers do not have.</exception>
    public FoundatioMessagingBuilder AddConsumer<THandler, TMessage>(HandlerOptions? options = null) where THandler : class, IMessageHandler<TMessage> where TMessage : class
    {
        var registrations = MessageHandlerRegistration.ForHandlerType(typeof(THandler), MessageHandlerKind.Consumer, ValidateConsumer(options));
        return AddHandlers(registrations.Where(r => r.MessageType == typeof(TMessage)).ToList(), typeof(THandler));
    }

    /// <summary>Handles messages sent with <see cref="IMessageClient.SendAsync{T}"/> using a delegate.</summary>
    /// <exception cref="ArgumentException"><paramref name="options"/> is a <see cref="SubscriptionOptions"/> that sets a Name or Scope, which consumers do not have.</exception>
    public FoundatioMessagingBuilder AddConsumer<T>(Func<T, IMessageContext, CancellationToken, Task> handler, HandlerOptions? options = null) where T : class
    {
        return AddHandlers([MessageHandlerRegistration.ForDelegate(handler, MessageHandlerKind.Consumer, ValidateConsumer(options))]);
    }

    /// <summary>
    /// Handles events published with <see cref="IMessageClient.PublishAsync{T}"/> for every <see cref="IMessageHandler{T}"/>
    /// that <typeparamref name="THandler"/> implements. Each service gets its own copy; use
    /// <see cref="SubscriptionScope.Instance"/> to give every running instance a copy.
    /// </summary>
    /// <remarks>
    /// Subscribers of one topic in one service share its subscription, and so each delivery: if one throws, all of them
    /// run again, and they must set the same <see cref="HandlerOptions.RetryPolicy"/>, <see cref="HandlerOptions.LeaseDuration"/>
    /// and <see cref="HandlerOptions.MaxConcurrency"/>, or the host fails to start. Give a subscriber its own
    /// <see cref="SubscriptionOptions.Name"/> to isolate it.
    /// </remarks>
    public FoundatioMessagingBuilder AddSubscriber<THandler>(SubscriptionOptions? options = null) where THandler : class => AddSubscriber(typeof(THandler), options);

    /// <summary>
    /// Like <see cref="AddSubscriber{THandler}(SubscriptionOptions?)"/>, for a handler class found at runtime, for example
    /// by scanning assemblies.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="handlerType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="handlerType"/> is not a concrete, closed class that implements <see cref="IMessageHandler{T}"/>.</exception>
    public FoundatioMessagingBuilder AddSubscriber(Type handlerType, SubscriptionOptions? options = null)
    {
        ValidateHandlerType(handlerType);
        return AddHandlers(MessageHandlerRegistration.ForHandlerType(handlerType, MessageHandlerKind.Subscriber, Validate(options ?? new SubscriptionOptions())).ToList(), handlerType);
    }

    /// <summary>
    /// Like <see cref="AddSubscriber{THandler}(SubscriptionOptions?)"/>, with options created from the app's services
    /// when the host starts, for example from configuration bound with <c>IOptions&lt;T&gt;</c>.
    /// </summary>
    public FoundatioMessagingBuilder AddSubscriber<THandler>(Func<IServiceProvider, SubscriptionOptions> options) where THandler : class => AddSubscriber(typeof(THandler), options);

    /// <summary>
    /// Like <see cref="AddSubscriber{THandler}(Func{IServiceProvider, SubscriptionOptions})"/>, for a handler class found
    /// at runtime; see <see cref="AddSubscriber(Type, SubscriptionOptions?)"/>.
    /// </summary>
    public FoundatioMessagingBuilder AddSubscriber(Type handlerType, Func<IServiceProvider, SubscriptionOptions> options)
    {
        ValidateHandlerType(handlerType);
        ArgumentNullException.ThrowIfNull(options);
        return AddHandlers(MessageHandlerRegistration.ForHandlerType(handlerType, MessageHandlerKind.Subscriber, new SubscriptionOptions(), options).ToList(), handlerType);
    }

    /// <summary>
    /// Like <see cref="AddSubscriber{THandler}(SubscriptionOptions?)"/>, for only <typeparamref name="TMessage"/> of the
    /// message types <typeparamref name="THandler"/> handles: for a class that subscribes to an event and also handles a
    /// command, so the command gets no subscription and the event no queue.
    /// </summary>
    public FoundatioMessagingBuilder AddSubscriber<THandler, TMessage>(SubscriptionOptions? options = null) where THandler : class, IMessageHandler<TMessage> where TMessage : class
    {
        var registrations = MessageHandlerRegistration.ForHandlerType(typeof(THandler), MessageHandlerKind.Subscriber, Validate(options ?? new SubscriptionOptions()));
        return AddHandlers(registrations.Where(r => r.MessageType == typeof(TMessage)).ToList(), typeof(THandler));
    }

    /// <summary>Handles events published with <see cref="IMessageClient.PublishAsync{T}"/> using a delegate.</summary>
    public FoundatioMessagingBuilder AddSubscriber<T>(Func<T, IMessageContext, CancellationToken, Task> handler, SubscriptionOptions? options = null) where T : class
    {
        return AddHandlers([MessageHandlerRegistration.ForDelegate(handler, MessageHandlerKind.Subscriber, Validate(options ?? new SubscriptionOptions()))]);
    }

    /// <summary>
    /// Runs only the registered handlers <paramref name="predicate"/> allows in this process, decided when the host
    /// starts, with the app's services, so which handlers a process runs can come from options or configuration that
    /// isn't known yet while services are registered (such as configuration a test host adds). Register every handler in
    /// every process, and let the predicate pick: for example, a web process that runs none and workers that each run
    /// a group. Each call adds a condition; a handler runs when all of them return true.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Handlers that share a queue or a durable subscription share each delivery, so they must run in the same
    /// processes: the host fails to start when the predicates run some of a source's handlers and leave out others.
    /// Give a group of subscribers its own <see cref="SubscriptionOptions.Name"/>, or a group of consumers' message
    /// types their own queue, to run it elsewhere. Instance subscriptions get every copy in every process, so they can't
    /// be split.
    /// </para>
    /// <para>
    /// A handler left out still makes its message type known, so this process can send and publish it, and the
    /// send/publish mix-up warning still knows how it is handled. A left-out consumer's options factory never runs. A
    /// subscriber's runs before the predicates, which see the resulting <see cref="MessageHandlerInfo.Scope"/>; when it
    /// throws and the predicates leave the subscriber out, the error is ignored and its subscription isn't checked for
    /// a split. <see cref="AddBacklogMetrics"/> counts the queues and durable subscriptions of left-out handlers too. The
    /// host logs at Information which handlers were left out.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// m.AddConsumer&lt;SendReceiptHandler&gt;()
    ///  .AddConsumer&lt;ExportReportHandler&gt;()
    ///  .RunHandlersWhere((sp, handler) => sp.GetRequiredService&lt;IOptions&lt;WorkerOptions&gt;&gt;().Value.Runs(handler.HandlerType));
    /// </code>
    /// </example>
    public FoundatioMessagingBuilder RunHandlersWhere(Func<IServiceProvider, MessageHandlerInfo, bool> predicate)
    {
        ThrowIfForTopics();
        ArgumentNullException.ThrowIfNull(predicate);
        _registrations.HandlerFilters.Add(predicate);
        return this;
    }

    /// <param name="registrations">The handlers to add.</param>
    /// <param name="handlerType">
    /// The handler class, registered as a scoped service unless the app registered it, so <c>ValidateOnBuild</c> (on by
    /// default in Development) reports a missing dependency when the host is built, not when a message arrives.
    /// </param>
    private FoundatioMessagingBuilder AddHandlers(System.Collections.Generic.IReadOnlyList<MessageHandlerRegistration> registrations, Type? handlerType = null)
    {
        ThrowIfForTopics();
        if (handlerType is not null)
            Services.TryAddScoped(handlerType);

        foreach (var registration in registrations)
        {
            if (registration.Kind == MessageHandlerKind.Consumer && _registrations.Handlers.Any(h => h.Kind == MessageHandlerKind.Consumer && h.MessageType == registration.MessageType))
                throw new ArgumentException($"{registration.MessageType.Name} already has a consumer. A sent message is handled by exactly one consumer; use AddSubscriber for events several handlers react to.");

            _registrations.Handlers.Add(registration);
        }

        return this;
    }

    private static void ValidateMessageType(Type messageType)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        if (messageType.IsValueType || messageType.ContainsGenericParameters)
            throw new ArgumentException($"{messageType.FullName ?? messageType.Name} must be a class or interface with no open generic parameters.", nameof(messageType));
    }

    private static void ValidateHandlerType(Type handlerType)
    {
        ArgumentNullException.ThrowIfNull(handlerType);
        if (!handlerType.IsClass || handlerType.ContainsGenericParameters)
            throw new ArgumentException($"{handlerType.FullName ?? handlerType.Name} must be a class with no open generic parameters.", nameof(handlerType));
    }

    private void ThrowIfForTopics()
    {
        if (_forTopics)
        {
            throw new InvalidOperationException("Inside ForTopics, only choose the topics' transport, for example ForTopics(t => t.UseRedis()). "
                + "Register handlers, map messages and change settings on the builder outside it.");
        }
    }

    internal static HandlerOptions ValidateConsumer(HandlerOptions? options)
    {
        if (options is SubscriptionOptions { Name: not null } or SubscriptionOptions { Scope: not null })
        {
            throw new ArgumentException("A consumer has no subscription, so SubscriptionOptions.Name and Scope do not apply to it: it receives from the queue its message type is "
                + "routed to, which you set with [Message(Queue = ...)] or MapMessage. Pass HandlerOptions, or register an event handler with AddSubscriber.", nameof(options));
        }

        return Validate(options ?? new HandlerOptions());
    }

    internal static T Validate<T>(T options) where T : HandlerOptions
    {
        options.Validate();
        (options.RetryPolicy)?.Validate();
        if (options is SubscriptionOptions { Name: { } name })
            MessageTypeRegistry.ValidateName(name, nameof(SubscriptionOptions.Name));

        return options;
    }
}
