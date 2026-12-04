using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>Registering handlers and message types from a catalog built at runtime: by type, by convention, and per process.</summary>
public class MessagingRegistrationTests : TestWithLoggingBase
{
    private readonly InMemoryMessageTransport _transport = new();
    private readonly HandlerCalls _calls = new();

    public MessagingRegistrationTests(ITestOutputHelper output) : base(output)
    {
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
        });

        await host.Client.SendAsync(new PlaceOrder(1), cancellationToken: TestCancellationToken);
        await host.Client.PublishAsync(new OrderPlaced(2), cancellationToken: TestCancellationToken);
        await _calls.WaitForAsync(2, TestCancellationToken);

        Assert.Equal(["OrderPlaced 2", "PlaceOrder 1"], _calls.Values.Order());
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

        Assert.Contains("IMessageHandler<T>", notAHandler.Message);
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
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubscribeAsync<ChargeCard>((_, _, _) => Task.CompletedTask, cancellationToken: TestCancellationToken));

        await client.SendAsync(new ChargeCard(3), cancellationToken: TestCancellationToken);
        await client.SendAsync(new RefundCard(3), cancellationToken: TestCancellationToken);
        await client.PublishAsync(new CardCharged(3), cancellationToken: TestCancellationToken);
        await client.SendAsync(new PlaceOrder(3), cancellationToken: TestCancellationToken);
        await client.PublishAsync(new PlaceOrder(3), cancellationToken: TestCancellationToken);

        Assert.Contains("tests.charge-card is a command", published.Message);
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
    public record OrderPlaced(int OrderId);
    public record ShipOrder(int OrderId);
    [Message("tests.attributed")] public record AttributedEvent(int OrderId);
    [Message("tests.charge-card", Kind = MessageKind.Command)] public record ChargeCard(int OrderId);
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

    public sealed class GenericHandler<T> : IMessageHandler<T> where T : class
    {
        public Task HandleAsync(T message, IMessageContext context, CancellationToken cancellationToken) => Task.CompletedTask;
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
