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

    public record PlaceOrder(int OrderId);
    public record OrderPlaced(int OrderId);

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
