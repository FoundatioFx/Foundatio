using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Resilience;
using Foundatio.Testing;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>Consume-side middleware: <see cref="FoundatioMessagingBuilder.UseMiddleware{TMiddleware}"/> and its delegate overload.</summary>
public class MessageMiddlewareTests : TestWithLoggingBase
{
    private const string TenantHeader = "tenant-id";
    private readonly ITestOutputHelper _output;
    private IHost? _host;

    public MessageMiddlewareTests(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Fact]
    public async Task UseMiddleware_RunsAroundEveryHandler_FirstRegisteredOutermost()
    {
        var calls = new ConcurrentQueue<string>();
        var harness = await StartAsync(m => m
            .UseMiddleware(async (message, context, next, ct) =>
            {
                calls.Enqueue($"outer before {message.GetType().Name} {context.MessageType}");
                await next();
                calls.Enqueue("outer after");
            })
            .UseMiddleware(async (_, _, next, _) =>
            {
                calls.Enqueue("inner before");
                await next();
                calls.Enqueue("inner after");
            })
            .AddConsumer<PlaceOrder>((_, _, _) =>
            {
                calls.Enqueue("consumer");
                return Task.CompletedTask;
            })
            .AddSubscriber<OrderShipped>((_, _, _) =>
            {
                calls.Enqueue("subscriber");
                return Task.CompletedTask;
            }), calls);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new PlaceOrder(1), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
        await client.PublishAsync(new OrderShipped(1), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal([
            "outer before PlaceOrder middleware.place-order", "inner before", "consumer", "inner after", "outer after",
            "outer before OrderShipped middleware.order-shipped", "inner before", "subscriber", "inner after", "outer after"
        ], calls);
        Assert.All(harness.HandledMessages, m => Assert.Equal(MessageOutcome.Completed, m.Outcome));
    }

    [Fact]
    public async Task UseMiddleware_ClassMiddleware_IsResolvedFromTheHandlersScope()
    {
        var seen = new ConcurrentQueue<string>();
        var harness = await StartAsync(m => m
            .UseMiddleware<TenantMiddleware>()
            .AddConsumer<PlaceOrderHandler>()
            .AddSubscriber<OrderShipped>((_, context, _) =>
            {
                seen.Enqueue($"delegate: {context.Services.GetRequiredService<TenantContext>().TenantId}");
                return Task.CompletedTask;
            }), seen);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new PlaceOrder(1), new SendOptions { Headers = new Dictionary<string, string> { [TenantHeader] = "acme" } }, TestCancellationToken);
        await client.PublishAsync(new OrderShipped(1), new PublishOptions { Headers = new Dictionary<string, string> { [TenantHeader] = "globex" } }, TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(["class: acme", "delegate: globex"], seen.Order());
        Assert.All(harness.HandledMessages, m => Assert.Equal(MessageOutcome.Completed, m.Outcome));
    }

    [Fact]
    public async Task UseMiddleware_ThatThrowsOrSkipsNext_DecidesTheOutcomeLikeTheHandler()
    {
        var handled = new ConcurrentQueue<int>();
        var harness = await StartAsync(m => m
            .UseMiddleware((message, _, next, _) => message switch
            {
                PlaceOrder { OrderId: 1 } => throw new InvalidOperationException("Rejected by middleware"),
                PlaceOrder { OrderId: 2 } => Task.CompletedTask,
                _ => next()
            })
            .AddConsumer<PlaceOrder>((order, _, _) =>
            {
                handled.Enqueue(order.OrderId);
                return Task.CompletedTask;
            }, new HandlerOptions { RetryPolicy = RetryPolicy.None }), handled);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendBatchAsync([new PlaceOrder(1), new PlaceOrder(2), new PlaceOrder(3)], cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal([3], handled);
        var outcomes = harness.HandledMessages.ToDictionary(m => ((PlaceOrder)m.Message!).OrderId, m => m.Outcome);
        Assert.Equal(MessageOutcome.DeadLettered, outcomes[1]);
        Assert.Equal(MessageOutcome.Completed, outcomes[2]);
        Assert.Equal(MessageOutcome.Completed, outcomes[3]);
    }

    [Fact]
    public async Task UseMiddleware_SeesContextDecisionsAndSetsThemForTheHandler()
    {
        var harness = await StartAsync(m => m
            .UseMiddleware(async (_, context, next, _) =>
            {
                if (context.Headers.ContainsKey("poison"))
                {
                    context.DeadLetter("Marked as poison");
                    return;
                }

                await next();
            })
            .AddConsumer<PlaceOrder>((_, _, _) => Task.CompletedTask), new object());
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new PlaceOrder(1), new SendOptions { Headers = new Dictionary<string, string> { ["poison"] = "1" } }, TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        var handled = Assert.Single(harness.HandledMessages);
        Assert.Equal(MessageOutcome.DeadLettered, handled.Outcome);
        Assert.Equal("Marked as poison", handled.Error);
    }

    [Fact]
    public async Task UseMiddleware_RunsAroundARuntimeSubscription()
    {
        var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await StartAsync(m => m.UseMiddleware<TenantMiddleware>(), new object());
        var subscriber = _host!.Services.GetRequiredService<IEventSubscriber>();
        await using var subscription = await subscriber.SubscribeAsync<OrderShipped>((_, context, _) =>
        {
            seen.TrySetResult(context.Services.GetRequiredService<TenantContext>().TenantId);
            return Task.CompletedTask;
        }, cancellationToken: TestCancellationToken);

        await _host.Services.GetRequiredService<IMessageClient>().PublishAsync(new OrderShipped(1), new PublishOptions { Headers = new Dictionary<string, string> { [TenantHeader] = "acme" } }, TestCancellationToken);

        Assert.Equal("acme", await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken));
    }

    [Fact]
    public void UseMiddleware_Null_Throws()
    {
        var services = new ServiceCollection();
        services.AddFoundatioMessaging(m =>
            Assert.Throws<ArgumentNullException>(() => m.UseMiddleware((Func<object, IMessageContext, Func<Task>, CancellationToken, Task>)null!)));
    }

    public override async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }

        await base.DisposeAsync();
    }

    private async Task<FoundatioTestHarness> StartAsync(Action<FoundatioMessagingBuilder> configure, object state)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddTestLogger(_output);
        builder.Services.AddSingleton(state.GetType(), state);
        builder.Services.AddScoped<TenantContext>();
        builder.Services.AddFoundatioMessaging(m => configure(m.UseServiceName("orders")));
        builder.Services.AddFoundatioTestHarness(o => o.RetryDelay = TimeSpan.Zero);
        _host = builder.Build();
        await _host.StartAsync(TestCancellationToken);
        return _host.Services.GetRequiredService<FoundatioTestHarness>();
    }

    [Message("middleware.place-order")]
    public record PlaceOrder(int OrderId);

    [Message("middleware.order-shipped", Topic = "middleware.orders")]
    public record OrderShipped(int OrderId);

    public sealed class TenantContext
    {
        public string? TenantId { get; set; }
    }

    public sealed class TenantMiddleware(TenantContext tenant) : IMessageMiddleware
    {
        public Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken cancellationToken)
        {
            tenant.TenantId = context.Headers.GetValueOrDefault(TenantHeader);
            return next();
        }
    }

    public sealed class PlaceOrderHandler(TenantContext tenant, ConcurrentQueue<string> seen) : IMessageHandler<PlaceOrder>
    {
        public Task HandleAsync(PlaceOrder message, IMessageContext context, CancellationToken cancellationToken)
        {
            seen.Enqueue($"class: {tenant.TenantId}");
            return Task.CompletedTask;
        }
    }
}
