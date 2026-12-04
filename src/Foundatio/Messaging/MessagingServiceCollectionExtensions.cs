using System;
using System.Linq;
using System.Reflection;
using Foundatio;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Monitoring;
using Foundatio.Serializer;
using Foundatio.Testing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers Foundatio messaging.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Adds Foundatio messaging: <see cref="IMessageClient"/> for sending and publishing, plus any handlers you register.
    /// Registered handlers start receiving when the host starts. Call as many times as you like; registrations accumulate.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddFoundatioMessaging(m => m
    ///     .UseInMemory()
    ///     .AddConsumer&lt;SendReceiptHandler&gt;()
    ///     .AddSubscriber&lt;OrderPlacedHandler&gt;());
    /// </code>
    /// </example>
    public static IServiceCollection AddFoundatioMessaging(this IServiceCollection services, Action<FoundatioMessagingBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var registrations = services.FirstOrDefault(d => d.ServiceType == typeof(MessagingRegistrations))?.ImplementationInstance as MessagingRegistrations;
        if (registrations is null)
        {
            registrations = new MessagingRegistrations();
            services.AddSingleton(registrations);
            services.AddOptions();
            services.TryAddSingleton(WorkTracker.Create);
            services.TryAddSingleton(sp => CreateRuntime(sp, registrations));
            OutgoingMiddlewareRegistrations.GetOrAdd(services);
            services.TryAddSingleton(sp => new DecoratedClient(CreateClient(sp, registrations)));

            // Created for each resolution when there is outgoing middleware, so it runs in the scope the client was resolved from.
            services.TryAddTransient<IMessageClient>(sp =>
            {
                var client = sp.GetRequiredService<DecoratedClient>().Client;
                var outgoing = sp.GetRequiredService<OutgoingPipeline>();
                return outgoing.IsEmpty ? client : new OutgoingMessageClient(client, outgoing, outgoing.ScopeOf(sp));
            });
            services.TryAddSingleton<IMessageAdmin>(sp =>
            {
                var runtime = sp.GetRequiredService<MessagingRuntime>();
                return new MessageAdmin(runtime, runtime.Handlers);
            });
            services.TryAddSingleton(sp => new MessagingStatus(sp.GetRequiredService<MessagingRuntime>(), sp.GetService<Foundatio.Messaging.Outbox.OutboxDispatcher>()));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MessagingHostedService>());
        }

        configure?.Invoke(new FoundatioMessagingBuilder(services, registrations));
        return services;
    }

    /// <summary>The app's client with its <see cref="FoundatioMessagingBuilder.DecorateClient"/> decorators, created once.</summary>
    private sealed record DecoratedClient(IMessageClient Client);

    private static IMessageClient CreateClient(IServiceProvider services, MessagingRegistrations registrations)
    {
        IMessageClient client = new MessageClient(services.GetRequiredService<MessagingRuntime>(), registrations.Handlers, registrations.Middleware);
        foreach (var decorate in registrations.ClientDecorators)
            client = decorate(services, client);

        return client;
    }

    private static MessagingRuntime CreateRuntime(IServiceProvider services, MessagingRegistrations registrations)
    {
        var options = services.GetRequiredService<IOptions<MessagingOptions>>().Value;
        options.Validate();
        options.DefaultRetryPolicy.Validate();

        var transport = services.GetService<TestHarnessRegistration>()?.Transport
            ?? services.GetService<IMessageTransport>()
            ?? throw new InvalidOperationException("No message transport is configured. Inside AddFoundatioMessaging, call UseInMemory(), a provider's UseRedis(), UseSqs(), UseKafka(), UseAzureServiceBus(), UseAzureStorageQueues() or UseRabbitMQ() (from Foundatio.Redis, Foundatio.AWS, Foundatio.Kafka, Foundatio.AzureServiceBus, Foundatio.AzureStorage or Foundatio.RabbitMQ), or UseTransport(). "
                + "ForTopics chooses only the topics' transport; queues need one too.");
        var topicTransport = services.GetService<TopicTransportRegistration>()?.Transport;

        // Left-out handlers' options are resolved too, so the predicates see each subscriber's scope and the validator
        // sees each handler's source.
        foreach (var handler in registrations.Handlers)
            handler.Resolve(services, handler.Kind == MessageHandlerKind.Consumer ? FoundatioMessagingBuilder.ValidateConsumer : FoundatioMessagingBuilder.Validate, options.TestRetryDelay);

        var handlers = registrations.HandlerFilters.Count == 0
            ? registrations.Handlers.ToList()
            : registrations.Handlers.Where(h => registrations.HandlerFilters.All(runs => runs(services, h.Info))).ToList();
        foreach (var handler in handlers)
            handler.UseMiddleware(registrations.Middleware);

        var types = new MessageTypeRegistry(registrations.Conventions);
        foreach (var (type, name, queue, topic, kind) in registrations.Maps)
            types.Map(type, name, queue, topic, kind);
        foreach (var handler in registrations.Handlers)
            types.GetRoute(handler.MessageType);
        foreach (var (type, _) in registrations.ProvisionedSubscriptions)
            types.GetRoute(type);

        string serviceName = options.ServiceName
            ?? services.GetService<IHostEnvironment>()?.ApplicationName
            ?? Assembly.GetEntryAssembly()?.GetName().Name
            ?? "foundatio";

        var runtime = new MessagingRuntime(transport, topicTransport, options, types,
            options.Serializer ?? services.GetService<ISerializer>() ?? DefaultSerializer.Instance,
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            options.TimeProvider ?? services.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceName, serviceNameIsDefault: options.ServiceName is null)
        {
            Observer = services.GetService<IMessagingObserver>(),
            Tracker = services.GetRequiredService<WorkTracker>(),
            Handlers = handlers
        };

        foreach (var messageType in handlers.Select(h => h.MessageType).Distinct())
            runtime.RegisterDerivedTypes(messageType);

        HandlerRegistrationValidator.Validate(runtime, registrations);
        return runtime;
    }
}
