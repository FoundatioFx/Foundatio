using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Foundatio;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Monitoring;
using Foundatio.Testing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers Foundatio messaging.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Adds Foundatio messaging: <see cref="IMessageClient"/> for sending and publishing, <see cref="IEventSubscriber"/>
    /// for subscribing at runtime, plus any handlers you register.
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
            services.TryAddSingleton<IEventSubscriber>(sp => new EventSubscriber(sp.GetRequiredService<MessagingRuntime>(), registrations.Middleware));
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
        IMessageClient client = new MessageClient(services.GetRequiredService<MessagingRuntime>(), registrations.Handlers);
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
            ?? throw new InvalidOperationException("No message transport is configured. Inside AddFoundatioMessaging, call UseInMemory(), a provider's UseRedis(), UseSqs(), UseKafka(), UseAzureServiceBus(), UseAzureStorageQueues(), UseRabbitMQ() or UseSqlServer() (from Foundatio.Redis, Foundatio.AWS, Foundatio.Kafka, Foundatio.AzureServiceBus, Foundatio.AzureStorage, Foundatio.RabbitMQ or Foundatio.SqlServer), or UseTransport(). "
                + "ForTopics chooses only the topics' transport; queues need one too.");
        var topicTransport = services.GetService<TopicTransportRegistration>()?.Transport;

        var (handlers, unresolved) = SelectHandlers(services, registrations, options.TestRetryDelay);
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
            RuntimeDefaults.GetSerializer(options.Serializer, services),
            services.GetRequiredService<IServiceScopeFactory>(),
            RuntimeDefaults.GetLoggerFactory(services),
            RuntimeDefaults.GetTimeProvider(options.TimeProvider, services),
            serviceName, serviceNameIsDefault: options.ServiceName is null)
        {
            Observer = services.GetService<IMessagingObserver>(),
            Tracker = services.GetRequiredService<WorkTracker>(),
            Handlers = handlers
        };

        foreach (var messageType in handlers.Select(h => h.MessageType).Distinct())
            runtime.RegisterDerivedTypes(messageType);

        var known = unresolved.Count == 0 ? registrations.Handlers : registrations.Handlers.Where(h => !unresolved.Contains(h)).ToList();
        HandlerRegistrationValidator.Validate(runtime, registrations, known);
        runtime.LeftOutSources = known.Except(handlers)
            .Where(h => h.Kind == MessageHandlerKind.Consumer || h.Scope == SubscriptionScope.Service && (h.SubscriptionName is not null || runtime.CanNameSubscriptionsByDefault))
            .Select(runtime.GetSource)
            .DistinctBy(s => s.ToString())
            .ToList();
        return runtime;
    }

    /// <summary>
    /// Resolves the handlers' options and applies <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/>. A consumer's
    /// options don't change what the predicates see or which queue it shares, so a left-out consumer's options factory
    /// never runs. A subscriber's factory runs before the predicates, which see the scope it returns; when it throws and
    /// the predicates leave the subscriber out (judged with the default scope), the failure is ignored, since a factory
    /// may need a service only the processes that run the subscriber register, and the subscriber is returned in
    /// <c>Unresolved</c>, whose sources can't be known.
    /// </summary>
    private static (List<MessageHandlerRegistration> Running, HashSet<MessageHandlerRegistration> Unresolved) SelectHandlers(IServiceProvider services, MessagingRegistrations registrations, TimeSpan? retryDelay)
    {
        static Func<HandlerOptions, HandlerOptions> ValidatorOf(MessageHandlerRegistration handler)
            => handler.Kind == MessageHandlerKind.Consumer ? FoundatioMessagingBuilder.ValidateConsumer : FoundatioMessagingBuilder.Validate;

        if (registrations.HandlerFilters.Count == 0)
        {
            foreach (var handler in registrations.Handlers)
                handler.Resolve(services, ValidatorOf(handler), retryDelay);

            return (registrations.Handlers.ToList(), []);
        }

        var failures = new Dictionary<MessageHandlerRegistration, Exception>();
        foreach (var handler in registrations.Handlers.Where(h => h.Kind == MessageHandlerKind.Subscriber))
        {
            try
            {
                handler.Resolve(services, ValidatorOf(handler), retryDelay);
            }
            catch (Exception ex) when (handler.OptionsFactory is not null)
            {
                failures[handler] = ex;
            }
        }

        var running = registrations.Handlers.Where(h => registrations.HandlerFilters.All(runs => runs(services, h.Info))).ToList();
        foreach (var handler in running)
        {
            if (failures.TryGetValue(handler, out var failure))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            if (handler.Kind == MessageHandlerKind.Consumer)
                handler.Resolve(services, ValidatorOf(handler), retryDelay);
        }

        if (failures.Count > 0 && services.GetService<ILoggerFactory>()?.CreateLogger(typeof(FoundatioMessagingBuilder)) is { } logger && logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var (handler, failure) in failures)
                logger.LogDebug(failure, "The options factory of {Handler}, which RunHandlersWhere leaves out of this process, failed, so its subscription is not checked here", handler.HandlerName);
        }

        return (running, failures.Keys.ToHashSet());
    }
}
