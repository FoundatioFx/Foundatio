using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Testing;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>Registering handlers and message types from a catalog built at runtime: by type, by convention, and per process.</summary>
public class MessagingRegistrationTests : TestWithLoggingBase
{
    private readonly InMemoryMessageTransport _transport = new();
    private readonly HandlerCalls _calls = new();
    private readonly ITestOutputHelper _output;

    public MessagingRegistrationTests(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Fact]
    public async Task TypeOverloads_RegisterHandlersAndMappingsFoundByReflection()
    {
        Type[] consumers = [typeof(PlaceOrderHandler)];
        Type[] subscribers = [typeof(OrderPlacedHandler)];
        await using var host = await StartAsync(m =>
        {
            m.MapMessage(typeof(PlaceOrder), "tests.place-order", queue: "tests.orders");
            foreach (var handler in consumers)
                m.AddConsumer(handler, new HandlerOptions { MaxConcurrency = 2 });
            foreach (var handler in subscribers)
                m.AddSubscriber(handler, _ => new SubscriptionOptions { Name = "audit" });
            m.ProvisionSubscription(typeof(OrderPlaced), "billing");
        });

        await host.Client.SendAsync(new PlaceOrder(1), cancellationToken: TestCancellationToken);
        await host.Client.PublishAsync(new OrderPlaced(2), cancellationToken: TestCancellationToken);
        await _calls.WaitForAsync(2, TestCancellationToken);
        var admin = host.Services.GetRequiredService<IMessageAdmin>();

        Assert.Equal(["OrderPlaced 2", "PlaceOrder 1"], _calls.Values.Order());
        Assert.Equal(MessageSource.Queue("tests.orders"), admin.GetQueue(typeof(PlaceOrder)));
        Assert.Equal(admin.GetSubscription<OrderPlaced>("billing"), admin.GetSubscription(typeof(OrderPlaced), "billing"));
        Assert.Equal(1, _transport.GetMessageCount(admin.GetSubscription(typeof(OrderPlaced), "billing")));
        Assert.Throws<ArgumentNullException>(() => admin.GetQueue(null!));
        var processors = host.Services.GetRequiredService<MessagingStatus>().GetProcessors().Select(p => p.Name).Order().ToList();
        Assert.Equal(["queue:tests.orders", $"subscription:{NameOf<OrderPlaced>()}/audit"], processors);
    }

    [Fact]
    public void TypeOverloads_RejectTypesTheGenericOnesWouldNotCompileFor()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentNullException>(() => services.AddFoundatioMessaging(m => m.AddConsumer((Type)null!)));
        Assert.Throws<ArgumentNullException>(() => services.AddFoundatioMessaging(m => m.MapMessage(null!, "tests.null")));
        var notAHandler = Assert.Throws<ArgumentException>(() => services.AddFoundatioMessaging(m => m.AddConsumer(typeof(PlaceOrder))));
        Assert.Throws<ArgumentException>(() => services.AddFoundatioMessaging(m => m.AddSubscriber(typeof(GenericHandler<>))));
        Assert.Throws<ArgumentException>(() => services.AddFoundatioMessaging(m => m.AddSubscriber(typeof(IMessageHandler<PlaceOrder>))));
        Assert.Throws<ArgumentException>(() => services.AddFoundatioMessaging(m => m.MapMessage(typeof(int), "tests.int")));
        Assert.Throws<ArgumentException>(() => services.AddFoundatioMessaging(m => m.MapMessage(typeof(List<>), "tests.list")));
        Assert.Throws<ArgumentNullException>(() => services.AddFoundatioMessaging(m => m.ProvisionSubscription(null!, "billing")));
        Assert.Throws<ArgumentException>(() => services.AddFoundatioMessaging(m => m.ProvisionSubscription(typeof(int), "billing")));
        Assert.Throws<ArgumentNullException>(() => new BacklogMetricsOptions().AddQueue(null!));

        Assert.Contains("IMessageHandler<T>", notAHandler.Message);
        services.AddFoundatioMessaging(m => m.MapMessage(typeof(IOrderEvent), "tests.order-event"));
    }

    [Fact]
    public async Task UseMessageConventions_NamesAndRoutesEveryTypeThatDoesNotNameItself()
    {
        var seen = new ConcurrentQueue<string>();
        await using var host = await StartAsync(m => m
            .UseMessageConventions(c =>
            {
                c.Name = type => $"tests.{type.Name.ToLowerInvariant()}";
                c.Queue = type => type == typeof(PlaceOrder) ? "tests.order-commands" : null;
            })
            .MapMessage<ShipOrder>("tests.ship")
            .AddConsumer<PlaceOrderHandler>()
            .AddSubscriber<OrderPlacedHandler>()
            .AddConsumer<ShipOrder>((_, context, _) => Record(seen, context))
            .AddSubscriber<AttributedEvent>((_, context, _) => Record(seen, context)));

        await host.Client.SendAsync(new PlaceOrder(1), cancellationToken: TestCancellationToken);
        await host.Client.PublishAsync(new OrderPlaced(2), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new ShipOrder(3), cancellationToken: TestCancellationToken);
        await host.Client.PublishAsync(new AttributedEvent(4), cancellationToken: TestCancellationToken);
        await _calls.WaitForAsync(2, TestCancellationToken);
        Assert.True(await _transport.WaitUntilIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken));

        var processors = host.Services.GetRequiredService<MessagingStatus>().GetProcessors().Select(p => p.Name).Order().ToList();
        Assert.Equal(["queue:tests.order-commands", "queue:tests.ship", "subscription:tests.attributed/tests", "subscription:tests.orderplaced/tests"], processors);
        Assert.Equal(["tests.attributed", "tests.ship"], seen.Order());
    }

    [Fact]
    public async Task MapMessage_LeavingQueueTopicOrKindUnset_KeepsWhatTheAttributeDeclaresOverAConvention()
    {
        await using var host = await StartAsync(m => m
            .MapMessage<ChargeCard>("tests.mapped-charge-card")
            .MapMessage<AttributedRoutes>("tests.mapped-routes")
            .UseMessageConventions(c =>
            {
                c.Queue = _ => "tests.convention-queue";
                c.Topic = _ => "tests.convention-topic";
                c.Kind = _ => MessageKind.Event;
            }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client.PublishAsync(new ChargeCard(1), cancellationToken: TestCancellationToken));
        await host.Client.SendAsync(new AttributedRoutes(2), cancellationToken: TestCancellationToken);
        var admin = host.Services.GetRequiredService<IMessageAdmin>();

        Assert.Equal(1, _transport.GetMessageCount(MessageSource.Queue("tests.attribute-queue")));
        Assert.Equal(MessageSource.Queue("tests.attribute-queue"), admin.GetQueue<AttributedRoutes>());
        Assert.Equal("tests.attribute-topic", admin.GetSubscription<AttributedRoutes>("audit").Topic);
        Assert.Equal("tests.convention-topic", admin.GetSubscription<ChargeCard>("audit").Topic);
    }

    [Fact]
    public async Task UseMessageConventions_GivingAnInvalidName_FailsAtStartupNamingTheType()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => StartAsync(m => m
            .UseMessageConventions(c => c.Name = type => $"tests/{type.Name}")
            .AddConsumer<PlaceOrderHandler>()));

        Assert.Contains(nameof(PlaceOrder), error.Message);
        Assert.Contains("convention", error.Message);
    }

    [Fact]
    public void UseMessageConventions_InsideForTopics_Throws()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddFoundatioMessaging(m => m.UseInMemory().ForTopics(t => t.UseInMemory().UseMessageConventions(c => c.Name = _ => "x"))));
        Assert.Throws<ArgumentNullException>(() => services.AddFoundatioMessaging(m => m.UseMessageConventions(null!)));
    }

    [Fact]
    public async Task MessageKind_DeclaredOnTheType_RejectsTheWrongCallInAProcessThatRunsNoHandlers()
    {
        await using var host = await StartAsync(m => m
            .MapMessage<CardCharged>("tests.card-charged", kind: MessageKind.Event)
            .UseMessageConventions(c => c.Kind = type => typeof(ICommand).IsAssignableFrom(type) ? MessageKind.Command : MessageKind.Unspecified));
        var client = host.Client;

        var published = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishAsync(new ChargeCard(1), cancellationToken: TestCancellationToken));
        var sent = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(new CardCharged(1), cancellationToken: TestCancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishAsync(new RefundCard(1), cancellationToken: TestCancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(new CardCharged(2), new SendOptions { Queue = "tests.elsewhere" }, TestCancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishBatchAsync<object>([new PlaceOrder(1), new ChargeCard(2)], cancellationToken: TestCancellationToken));
        var subscribed = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Subscriber.SubscribeAsync<ChargeCard>((_, _, _) => Task.CompletedTask, cancellationToken: TestCancellationToken));

        await client.SendAsync(new ChargeCard(3), cancellationToken: TestCancellationToken);
        await client.SendAsync(new RefundCard(3), cancellationToken: TestCancellationToken);
        await client.PublishAsync(new CardCharged(3), cancellationToken: TestCancellationToken);
        await client.SendAsync(new PlaceOrder(3), cancellationToken: TestCancellationToken);
        await client.PublishAsync(new PlaceOrder(3), cancellationToken: TestCancellationToken);

        Assert.Contains("tests.charge-card is a command", published.Message);
        Assert.Contains("register a consumer with AddConsumer instead of subscribing", subscribed.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("publishing", subscribed.Message);
        Assert.Contains("SendAsync", published.Message);
        Assert.Contains("tests.card-charged is an event", sent.Message);
        Assert.Contains("PublishAsync", sent.Message);
        Assert.Equal(0, _transport.GetMessageCount(MessageSource.Queue("tests.elsewhere")));
    }

    [Fact]
    public async Task MessageKind_OfAHandledType_ThatDisagreesWithItsRegistration_FailsAtStartup()
    {
        var consumed = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(m => m
            .MapMessage<CardCharged>("tests.card-charged", kind: MessageKind.Event)
            .AddConsumer<CardCharged>((_, _, _) => Task.CompletedTask)));
        var subscribed = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(m => m.AddSubscriber<ChargeCard>((_, _, _) => Task.CompletedTask)));

        Assert.Contains("tests.card-charged is an event", consumed.Message);
        Assert.Contains("AddSubscriber", consumed.Message);
        Assert.Contains("tests.charge-card is a command", subscribed.Message);
        Assert.Contains("AddConsumer", subscribed.Message);
    }

    [Fact]
    public async Task RunHandlersWhere_DecidedFromOptionsAtStart_RunsOnlyTheHandlersItAllows()
    {
        var seen = new ConcurrentQueue<MessageHandlerInfo>();
        await using var host = await StartAsync(m =>
        {
            m.AddConsumer<PlaceOrderHandler>()
                .AddSubscriber<OrderPlacedHandler>()
                .AddConsumer<ShipOrder>((_, _, _) => _calls.AddAsync("ShipOrder"))
                .RunHandlersWhere((services, handler) =>
                {
                    seen.Enqueue(handler);
                    return services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WorkerSettings>>().Value.Runs(handler.HandlerType?.Name ?? handler.MessageType.Name);
                })
                .RunHandlersWhere((_, handler) => handler.HandlerKind == MessageHandlerKind.Consumer);

            // Composition read when the host starts, so configuration added after registration counts.
            m.Services.Configure<WorkerSettings>(o => o.Handlers = [nameof(PlaceOrderHandler), nameof(OrderPlacedHandler)]);
        });

        await host.Client.SendAsync(new PlaceOrder(1), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new ShipOrder(2), cancellationToken: TestCancellationToken);
        await host.Client.PublishAsync(new OrderPlaced(3), cancellationToken: TestCancellationToken);
        await _calls.WaitForAsync(1, TestCancellationToken);

        Assert.Equal(["PlaceOrder 1"], _calls.Values);
        Assert.Equal(["queue:" + NameOf<PlaceOrder>()], host.Services.GetRequiredService<MessagingStatus>().GetProcessors().Select(p => p.Name));
        Assert.Equal(["queue:" + NameOf<PlaceOrder>()], host.Services.GetRequiredService<IMessageAdmin>().GetSources().Select(s => s.ToString()));
        Assert.Equal(1, _transport.GetMessageCount(MessageSource.Queue(NameOf<ShipOrder>())));
        Assert.Equal([typeof(PlaceOrderHandler), typeof(OrderPlacedHandler), null], seen.Select(h => h.HandlerType));
        Assert.Equal([typeof(PlaceOrder), typeof(OrderPlaced), typeof(ShipOrder)], seen.Select(h => h.MessageType));
        Assert.Equal([MessageHandlerKind.Consumer, MessageHandlerKind.Subscriber, MessageHandlerKind.Consumer], seen.Select(h => h.HandlerKind));
        var started = Assert.Single(Log.LogEntries, e => e.Message.Contains("RunHandlersWhere", StringComparison.Ordinal));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Information, started.LogLevel);
        Assert.Contains("1 of 3", started.Message);
        Assert.Contains($"{nameof(OrderPlacedHandler)} ({NameOf<OrderPlaced>()})", started.Message);
    }

    [Fact]
    public async Task RunHandlersWhere_SplittingTheHandlersOfOneSubscriptionOrQueue_FailsAtStartupNamingThem()
    {
        var subscription = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(m => m
            .AddSubscriber<OrderPlacedHandler>()
            .AddSubscriber<OrderPlaced>((_, _, _) => Task.CompletedTask)
            .RunHandlersWhere((_, handler) => handler.HandlerType == typeof(OrderPlacedHandler))));
        var queue = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(m => m
            .MapMessage<PlaceOrder>("tests.place-order", queue: "tests.order-commands")
            .MapMessage<ShipOrder>("tests.ship-order", queue: "tests.order-commands")
            .AddConsumer<PlaceOrderHandler>()
            .AddConsumer<ShipOrder>((_, _, _) => Task.CompletedTask)
            .RunHandlersWhere((_, handler) => handler.MessageType == typeof(ShipOrder))));

        Assert.Contains($"runs {nameof(OrderPlacedHandler)} ({NameOf<OrderPlaced>()})", subscription.Message);
        Assert.Contains($"leaves out OrderPlaced delegate ({NameOf<OrderPlaced>()})", subscription.Message);
        Assert.Contains($"subscription:{NameOf<OrderPlaced>()}/tests", subscription.Message);
        Assert.Contains("SubscriptionOptions.Name", subscription.Message);
        Assert.Contains($"leaves out {nameof(PlaceOrderHandler)} (tests.place-order)", queue.Message);
        Assert.Contains("queue:tests.order-commands", queue.Message);
        Assert.Contains("[Message(Queue = ...)]", queue.Message);
    }

    [Fact]
    public async Task RunHandlersWhere_SplittingSubscribersWithSubscriptionsOfTheirOwn_HandlesEveryEventWithEveryHandler()
    {
        var counts = new ConcurrentDictionary<string, int>();
        void Register(FoundatioMessagingBuilder m, Type runs) => m
            .AddSubscriber<WelcomeHandler>()
            .AddSubscriber<CrmHandler>(_ => new SubscriptionOptions { Name = "tests-crm" })
            .AddSubscriber<LocalCacheHandler>(new SubscriptionOptions { Scope = SubscriptionScope.Instance })
            .RunHandlersWhere((_, handler) => handler.Scope == SubscriptionScope.Instance || handler.HandlerType == runs);

        await using var first = await StartAsync(m => Register(m, typeof(WelcomeHandler)), s => s.AddSingleton(counts));
        await using var second = await StartAsync(m => Register(m, typeof(CrmHandler)), s => s.AddSingleton(counts));
        for (int i = 0; i < 10; i++)
            await first.Client.PublishAsync(new OrderPlaced(i), cancellationToken: TestCancellationToken);
        Assert.True(await _transport.WaitUntilIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken));

        Assert.Equal(10, counts.GetValueOrDefault(nameof(WelcomeHandler)));
        Assert.Equal(10, counts.GetValueOrDefault(nameof(CrmHandler)));
        Assert.Equal(20, counts.GetValueOrDefault(nameof(LocalCacheHandler)));
    }

    [Fact]
    public async Task RunHandlersWhere_LeavingNoneOfTheRegisteredHandlers_SaysSoWithoutWarningAndStillCatchesAMixUp()
    {
        await using var host = await StartAsync(m => m
            .AddConsumer<PlaceOrderHandler>()
            .AddSubscriber<OrderPlacedHandler>()
            .RunHandlersWhere((_, _) => false));

        await host.Client.PublishAsync(new PlaceOrder(1), cancellationToken: TestCancellationToken);

        Assert.Empty(host.Services.GetRequiredService<MessagingStatus>().GetProcessors());
        var leftNone = Assert.Single(Log.LogEntries, e => e.Message.Contains("RunHandlersWhere left none of the 2", StringComparison.Ordinal));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Information, leftNone.LogLevel);
        var warnings = Log.LogEntries.Where(e => e.LogLevel == Microsoft.Extensions.Logging.LogLevel.Warning).Select(e => e.Message).ToList();
        Assert.Contains(warnings, w => w.StartsWith($"{NameOf<PlaceOrder>()} was published with PublishAsync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunHandlersWhere_UnderTheTestHarness_LeavesTheSameHandlersOut()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddTestLogger(_output);
        builder.Services.AddSingleton(_calls);
        builder.Services.AddFoundatioMessaging(m => m.UseServiceName("tests")
            .AddConsumer<PlaceOrderHandler>()
            .AddSubscriber<OrderPlacedHandler>()
            .RunHandlersWhere((_, handler) => handler.HandlerType != typeof(PlaceOrderHandler)));
        builder.Services.AddFoundatioTestHarness();
        using var host = builder.Build();
        await host.StartAsync(TestCancellationToken);
        var harness = host.Services.GetRequiredService<FoundatioTestHarness>();
        var client = host.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new PlaceOrder(1), cancellationToken: TestCancellationToken);
        await client.PublishAsync(new OrderPlaced(2), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(cancellationToken: TestCancellationToken);
        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => harness.WaitForHandledByAsync<PlaceOrderHandler>(timeout: TimeSpan.FromMilliseconds(200), cancellationToken: TestCancellationToken));

        Assert.Equal(["OrderPlaced 2"], _calls.Values);
        Assert.Contains("RunHandlersWhere", timeout.Message);
        await host.StopAsync(TestCancellationToken);
    }

    [Fact]
    public async Task RunHandlersWhere_LeavingOutHandlersWhoseOptionsNeedAServiceThisProcessLacks_StartsWithoutCreatingThem()
    {
        // Arrange
        int consumerOptions = 0;
        HandlerOptions WorkerOnlyConsumer(IServiceProvider sp)
        {
            Interlocked.Increment(ref consumerOptions);
            return sp.GetRequiredService<WorkerOnlySettings>().Consumer;
        }

        static SubscriptionOptions WorkerOnlySubscriber(IServiceProvider sp) => sp.GetRequiredService<WorkerOnlySettings>().Subscriber;

        // Act
        await using var web = await StartAsync(m => m
            .AddConsumer<PlaceOrderHandler>(WorkerOnlyConsumer)
            .AddSubscriber<OrderPlacedHandler>(WorkerOnlySubscriber)
            .RunHandlersWhere((sp, _) => sp.GetService<WorkerOnlySettings>() is not null));
        var worker = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(m => m
            .AddConsumer<PlaceOrderHandler>()
            .AddSubscriber<OrderPlacedHandler>(WorkerOnlySubscriber)
            .RunHandlersWhere((_, _) => true)));

        // Assert
        Assert.Equal(0, consumerOptions);
        Assert.Empty(web.Services.GetRequiredService<MessagingStatus>().GetProcessors());
        Assert.Contains(nameof(WorkerOnlySettings), worker.Message);
    }

    [Fact]
    public void RunHandlersWhere_WithoutAPredicate_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddFoundatioMessaging(m => m.RunHandlersWhere(null!)));
    }

    public override async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync();
        await base.DisposeAsync();
    }

    private Task<MessagingTestHost> StartAsync(Action<FoundatioMessagingBuilder> configure, Action<IServiceCollection>? services = null)
    {
        return MessagingTestHost.StartAsync(_transport, Log, "tests", configure, s =>
        {
            s.AddSingleton(_calls);
            services?.Invoke(s);
        });
    }

    private static string NameOf<T>() => typeof(T).FullName!.Replace('+', '.');

    private static Task Record(ConcurrentQueue<string> seen, IMessageContext context)
    {
        seen.Enqueue(context.MessageType);
        return Task.CompletedTask;
    }

    public record PlaceOrder(int OrderId);
    public sealed record WorkerOnlySettings(HandlerOptions Consumer, SubscriptionOptions Subscriber);
    public record OrderPlaced(int OrderId);
    public interface IOrderEvent;
    public record ShipOrder(int OrderId);
    [Message("tests.attributed")] public record AttributedEvent(int OrderId);
    [Message("tests.charge-card", Kind = MessageKind.Command)] public record ChargeCard(int OrderId);
    [Message("tests.routes", Queue = "tests.attribute-queue", Topic = "tests.attribute-topic", Kind = MessageKind.Command)] public record AttributedRoutes(int OrderId);
    public record CardCharged(int OrderId);
    public interface ICommand;
    public record RefundCard(int OrderId) : ICommand;

    public sealed class PlaceOrderHandler(HandlerCalls calls) : IMessageHandler<PlaceOrder>
    {
        public Task HandleAsync(PlaceOrder message, IMessageContext context, CancellationToken cancellationToken) => calls.AddAsync($"PlaceOrder {message.OrderId}");
    }

    public sealed class OrderPlacedHandler(HandlerCalls calls) : IMessageHandler<OrderPlaced>
    {
        public Task HandleAsync(OrderPlaced message, IMessageContext context, CancellationToken cancellationToken) => calls.AddAsync($"OrderPlaced {message.OrderId}");
    }

    public sealed class WelcomeHandler(ConcurrentDictionary<string, int> counts) : IMessageHandler<OrderPlaced>
    {
        public Task HandleAsync(OrderPlaced message, IMessageContext context, CancellationToken cancellationToken) => Count(counts, nameof(WelcomeHandler));
    }

    public sealed class CrmHandler(ConcurrentDictionary<string, int> counts) : IMessageHandler<OrderPlaced>
    {
        public Task HandleAsync(OrderPlaced message, IMessageContext context, CancellationToken cancellationToken) => Count(counts, nameof(CrmHandler));
    }

    public sealed class LocalCacheHandler(ConcurrentDictionary<string, int> counts) : IMessageHandler<OrderPlaced>
    {
        public Task HandleAsync(OrderPlaced message, IMessageContext context, CancellationToken cancellationToken) => Count(counts, nameof(LocalCacheHandler));
    }

    private static Task Count(ConcurrentDictionary<string, int> counts, string name)
    {
        counts.AddOrUpdate(name, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }

    public sealed class GenericHandler<T> : IMessageHandler<T> where T : class
    {
        public Task HandleAsync(T message, IMessageContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class WorkerSettings
    {
        public string[] Handlers { get; set; } = [];

        public bool Runs(string name) => Handlers.Contains(name);
    }

    public sealed class HandlerCalls
    {
        private readonly ConcurrentQueue<string> _values = new();
        private readonly SemaphoreSlim _added = new(0);

        public IReadOnlyCollection<string> Values => _values;

        public Task AddAsync(string value)
        {
            _values.Enqueue(value);
            _added.Release();
            return Task.CompletedTask;
        }

        public async Task WaitForAsync(int count, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            for (int i = 0; i < count; i++)
                await _added.WaitAsync(timeout.Token);
        }
    }
}
