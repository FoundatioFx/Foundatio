using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Exceptionless;
using Foundatio.AsyncEx;
using Foundatio.Messaging;
using Foundatio.Tests.Extensions;
using Foundatio.Tests.Serializer;
using Foundatio.Tests.Utility;
using Foundatio.Utility;
using Foundatio.Xunit;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Messaging;

public abstract class MessageBusTestBase : TestWithLoggingBase
{
    protected MessageBusTestBase(ITestOutputHelper output) : base(output)
    {
        Log.SetLogLevel<ScheduledTimer>(LogLevel.Debug);
    }

    protected virtual IMessageBus? GetMessageBus(Func<SharedMessageBusOptions, SharedMessageBusOptions>? config = null)
    {
        return null;
    }

    protected virtual Task CleanupMessageBusAsync(IMessageBus messageBus)
    {
        messageBus?.Dispose();
        return Task.CompletedTask;
    }

    public virtual async Task CanUseMessageOptionsAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        try
        {
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == FoundatioDiagnostics.ActivitySource.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => _logger.LogInformation("Start: {ActivityDisplayName}", activity.DisplayName),
                ActivityStopped = activity => _logger.LogInformation("Stop: {ActivityDisplayName}", activity.DisplayName),
            };

            ActivitySource.AddActivityListener(listener);

            using var activity = FoundatioDiagnostics.ActivitySource.StartActivity("Parent");
            Assert.NotNull(activity);
            Assert.NotNull(Activity.Current);
            Assert.Equal(Activity.Current, activity);

            var countdown = new AsyncCountdownEvent(1);
            await messageBus.SubscribeAsync<IMessage<SimpleMessageA>>(msg =>
            {
                _logger.LogTrace("Got message");

                Assert.Equal("Hello", msg.Body.Data);
                Assert.True(msg.Body.Items.ContainsKey("Test"));

                Assert.Equal(FindProperty(msg.Properties, "traceparent"), msg.CorrelationId);
                Assert.Equal(activity.TraceId, Activity.Current.TraceId);
                Assert.Equal(2, msg.Properties.Count);
                Assert.Contains(msg.Properties, i => i.Key == "hey" && i.Value.ToString() == "now");
                AssertTraceParent(FindProperty(msg.Properties, "traceparent"), activity.TraceId);
                countdown.Signal();
                _logger.LogTrace("Set event");
            });

            await Task.Delay(1000);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello",
                Items = { { "Test", "Test" } }
            }, new MessageOptions
            {
                Properties = new Dictionary<string, string>
                {
                    { "hey", "now" }
                }
            }, TestCancellationToken);
            _logger.LogTrace("Published one...");

            await countdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSendMessageAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                _logger.LogTrace("Got message");
                Assert.Equal("Hello", msg.Data);
                Assert.True(msg.Items.ContainsKey("Test"));
                countdown.Signal();
                _logger.LogTrace("Set event");
            }, TestCancellationToken);

            await Task.Delay(100, TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello",
                Items = { { "Test", "Test" } }
            }, cancellationToken: TestCancellationToken);
            _logger.LogTrace("Published one...");

            await countdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanHandleNullMessageAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            // Publishing null should throw ArgumentNullException
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await messageBus.PublishAsync<object>(null!));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSendDerivedMessageAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                _logger.LogTrace("Got message");
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
                _logger.LogTrace("Set event");
            }, TestCancellationToken);

            await Task.Delay(100, TestCancellationToken);
            await messageBus.PublishAsync(new DerivedSimpleMessageA
            {
                Data = "Hello"
            });
            _logger.LogTrace("Published one...");
            await countdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSendMappedMessageAsync()
    {
        using var messageBus = GetMessageBus(b =>
        {
            b.MessageTypeMappings.Add(nameof(SimpleMessageA), typeof(SimpleMessageA));
            return b;
        });
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                _logger.LogTrace("Got message");
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
                _logger.LogTrace("Set event");
            }, TestCancellationToken);

            await Task.Delay(100, TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);
            _logger.LogTrace("Published one...");
            await countdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSendDelayedMessageAsync()
    {
        const int numConcurrentMessages = 1000;
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            // Arrange
            var countdown = new AsyncCountdownEvent(numConcurrentMessages);
            int messages = 0;
            int optionsVerifiedCount = 0;

            await messageBus.SubscribeAsync<IMessage<SimpleMessageA>>(msg =>
            {
                Assert.Equal("Hello", msg.Body.Data);

                // Verify options are preserved through delayed delivery
                if (!String.IsNullOrEmpty(msg.CorrelationId) && msg.CorrelationId.StartsWith("correlation-"))
                {
                    Assert.True(msg.Properties.TryGetValue("TestKey", out var value));
                    Assert.Equal("TestValue", value);
                    Interlocked.Increment(ref optionsVerifiedCount);
                }

                if (Interlocked.Increment(ref messages) % 50 == 0)
                    _logger.LogTrace("Total Processed {Messages} messages", messages);

                countdown.Signal();
            });

            // Act
            var sw = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(1, numConcurrentMessages), async (i, _) =>
            {
                await messageBus.PublishAsync(new SimpleMessageA
                {
                    Data = "Hello",
                    Count = i
                }, new MessageOptions
                {
                    DeliveryDelay = TimeSpan.FromMilliseconds(RandomData.GetInt(0, 100)),
                    CorrelationId = $"correlation-{i}",
                    Properties = new Dictionary<string, string> { { "TestKey", "TestValue" } }
                }, TestCancellationToken);

                if (i % 500 == 0)
                    _logger.LogTrace("Published 500 messages...");
            });

            await countdown.WaitAsync(TimeSpan.FromSeconds(30));
            sw.Stop();

            // Assert
            _logger.LogTrace("Processed {Processed} in {Duration:g}", numConcurrentMessages - countdown.CurrentCount, sw.Elapsed);
            Assert.Equal(0, countdown.CurrentCount);
            Assert.InRange(sw.Elapsed.TotalMilliseconds, 50, 30000);
            Assert.Equal(numConcurrentMessages, optionsVerifiedCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSubscribeConcurrentlyAsync()
    {
        const int iterations = 100;
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(iterations * 10);
            await Parallel.ForEachAsync(Enumerable.Range(1, 10), async (_, ct) =>
            {
                await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
                {
                    Assert.Equal("Hello", msg.Data);
                    countdown.Signal();
                }, cancellationToken: ct);
            });

            await Parallel.ForEachAsync(Enumerable.Range(1, iterations), async (_, _) => await messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken));
            await countdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanReceiveMessagesConcurrentlyAsync()
    {
        const int iterations = 100;
        var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        var messageBuses = new List<IMessageBus>(10);
        try
        {
            var countdown = new AsyncCountdownEvent(iterations * 10);
            await Parallel.ForEachAsync(Enumerable.Range(1, 10), async (_, ct) =>
            {
                var bus = GetMessageBus();
                Assert.NotNull(bus);
                await bus.SubscribeAsync<SimpleMessageA>(msg =>
                {
                    Assert.Equal("Hello", msg.Data);
                    countdown.Signal();
                }, cancellationToken: ct);

                messageBuses.Add(bus);
            });

            var subscribe = Parallel.ForEachAsync(Enumerable.Range(1, iterations), async (i, ct) =>
            {
                await Task.Delay(RandomData.GetInt(0, 10), ct);
                var randomBus = messageBuses.Random();
                Assert.NotNull(randomBus);
                await randomBus.SubscribeAsync<NeverPublishedMessage>(msg => Task.CompletedTask, cancellationToken: ct);
            });

            var publish = Parallel.ForEachAsync(Enumerable.Range(1, iterations + 3), async (i, _) =>
            {
                await (i switch
                {
                    1 => messageBus.PublishAsync(new DerivedSimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    2 => messageBus.PublishAsync(new Derived2SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    3 => messageBus.PublishAsync(new Derived3SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    4 => messageBus.PublishAsync(new Derived4SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    5 => messageBus.PublishAsync(new Derived5SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    6 => messageBus.PublishAsync(new Derived6SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    7 => messageBus.PublishAsync(new Derived7SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    8 => messageBus.PublishAsync(new Derived8SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    9 => messageBus.PublishAsync(new Derived9SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    10 => messageBus.PublishAsync(new Derived10SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    iterations + 1 => messageBus.PublishAsync(new { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    iterations + 2 => messageBus.PublishAsync(new SimpleMessageC { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    iterations + 3 => messageBus.PublishAsync(new SimpleMessageB { Data = "Hello" }, cancellationToken: TestCancellationToken),
                    _ => messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken)
                });
            });

            await Task.WhenAll(subscribe, publish);
            await countdown.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            foreach (var mb in messageBuses)
                await CleanupMessageBusAsync(mb);

            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSendMessageToMultipleSubscribersAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(3);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanTolerateSubscriberFailureAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(4);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg => throw new Exception());
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task WillOnlyReceiveSubscribedMessageTypeAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            await messageBus.SubscribeAsync<SimpleMessageB>(msg =>
            {
                Assert.Fail("Received wrong message type");
            }, TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task WillReceiveDerivedMessageTypesAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(2);
            await messageBus.SubscribeAsync<ISimpleMessage>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            });
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageB
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageC
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSubscribeToRawMessagesAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(3);
            await messageBus.SubscribeAsync(msg =>
            {
                Assert.NotNull(msg.Type);
                Assert.True(msg.Type.Contains(nameof(SimpleMessageA))
                            || msg.Type.Contains(nameof(SimpleMessageB))
                            || msg.Type.Contains(nameof(SimpleMessageC)));
                countdown.Signal();
            });
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageB
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageC
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanSubscribeToAllMessageTypesAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(3);
            await messageBus.SubscribeAsync<object>(msg =>
            {
                countdown.Signal();
            }, TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageB
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageC
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task WontKeepMessagesWithNoSubscribersAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await Task.Delay(100, TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown.Signal();
            }, TestCancellationToken);

            await Assert.ThrowsAsync<TimeoutException>(async () => await countdown.WaitAsync(TimeSpan.FromMilliseconds(100)));
            Assert.Equal(1, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanCancelSubscriptionAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus == null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(2);

            long messageCount = 0;
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
            await messageBus.SubscribeAsync<SimpleMessageA>(async msg =>
            {
                _logger.LogTrace("SimpleAMessage received");
                Interlocked.Increment(ref messageCount);
                await cancellationTokenSource.CancelAsync();
                countdown.Signal();
            }, cancellationTokenSource.Token);

            // NOTE: This subscriber will not be canceled.
            await messageBus.SubscribeAsync<object>(_ => countdown.Signal(), TestCancellationToken);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, countdown.CurrentCount);
            Assert.Equal(1, messageCount);

            countdown.AddCount(1);
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "Hello"
            }, cancellationToken: TestCancellationToken);

            await countdown.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, countdown.CurrentCount);
            Assert.Equal(1, messageCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task CanReceiveFromMultipleSubscribersAsync()
    {
        using var messageBus1 = GetMessageBus();
        if (messageBus1 == null)
            return;

        try
        {
            var countdown1 = new AsyncCountdownEvent(1);
            await messageBus1.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                countdown1.Signal();
            }, TestCancellationToken);

            using var messageBus2 = GetMessageBus();
            Assert.NotNull(messageBus2);

            try
            {
                var countdown2 = new AsyncCountdownEvent(1);
                await messageBus2.SubscribeAsync<SimpleMessageA>(msg =>
                {
                    Assert.Equal("Hello", msg.Data);
                    countdown2.Signal();
                }, TestCancellationToken);

                await messageBus1.PublishAsync(new SimpleMessageA
                {
                    Data = "Hello"
                }, cancellationToken: TestCancellationToken);

                await countdown1.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, countdown1.CurrentCount);
                await countdown2.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, countdown2.CurrentCount);
            }
            finally
            {
                await CleanupMessageBusAsync(messageBus2);
            }
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus1);
        }
    }

    public virtual async Task CanDisposeWithNoSubscribersOrPublishersAsync()
    {
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        using (messageBus)
        {
            // Empty using statement to ensure Dispose is called
        }

        await CleanupMessageBusAsync(messageBus);
    }

    public virtual async Task CanHandlePoisonedMessageAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        long handlerInvocations = 0;

        try
        {
            await messageBus.SubscribeAsync<SimpleMessageA>(_ =>
            {
                _logger.LogTrace("SimpleAMessage received");
                Interlocked.Increment(ref handlerInvocations);
                throw new Exception("Poisoned message");
            });

            // Act
            await messageBus.PublishAsync(new SimpleMessageA(), cancellationToken: TestCancellationToken);
            _logger.LogTrace("Published one...");

            await Task.Delay(TimeSpan.FromSeconds(3));

            // Assert
            Assert.InRange(handlerInvocations, 1, 5);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task DisposeAsync_CalledMultipleTimes_IsIdempotentAsync()
    {
        // Arrange
        var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            // Act
            await messageBus.DisposeAsync();
            await messageBus.DisposeAsync();
            await messageBus.DisposeAsync();

            // Assert - no exception thrown
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task DisposeAsync_WhilePublishing_CompletesWithoutDeadlockAsync()
    {
        // Arrange
        var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            var subscriberStarted = new AsyncAutoResetEvent(false);

            await messageBus.SubscribeAsync<SimpleMessageA>(async msg =>
            {
                subscriberStarted.Set();
                await Task.Delay(500, TestCancellationToken);
            });

            // Act
            _ = messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken);
            await subscriberStarted.WaitAsync(TestCancellationToken);

            await messageBus.DisposeAsync();

            // Assert - no deadlock or exception thrown
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task DisposeAsync_WithNoSubscribersOrPublishers_CompletesWithoutExceptionAsync()
    {
        // Arrange
        var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            // Act
            await messageBus.DisposeAsync();

            // Assert - no exception thrown
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_AfterDispose_ThrowsMessageBusExceptionAsync()
    {
        // Arrange
        var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            await messageBus.DisposeAsync();

            // Act & Assert
            await Assert.ThrowsAsync<MessageBusException>(async () =>
                await messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    /// <summary>
    /// Verifies that cancellation is surfaced as OperationCanceledException, not swallowed
    /// or wrapped in MessageBusException. This ensures callers can distinguish between
    /// cancellation and actual publish failures.
    /// </summary>
    public virtual async Task PublishAsync_WithCancellation_ThrowsOperationCanceledExceptionAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            // Act & Assert
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await messageBus.PublishAsync(new SimpleMessageA(), cancellationToken: new CancellationToken(true)));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithDelayedMessageAndDisposeBeforeDelivery_DiscardsMessageAsync()
    {
        // Arrange
        var messageReceived = new AsyncAutoResetEvent(false);
        var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                _logger.LogTrace("Got message - this should NOT happen");
                messageReceived.Set();
            }, TestCancellationToken);

            // Act
            await messageBus.PublishAsync(new SimpleMessageA
            {
                Data = "ShouldBeDiscarded"
            }, new MessageOptions { DeliveryDelay = TimeSpan.FromSeconds(1) }, TestCancellationToken);

            _logger.LogTrace("Published delayed message, disposing immediately...");
            messageBus.Dispose();
            messageBus = null;

            // Assert
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => messageReceived.WaitAsync(cts.Token));
        }
        finally
        {
            if (messageBus is not null)
                await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithSerializationFailure_ThrowsSerializerExceptionAsync()
    {
        // Arrange
        var faultSerializer = new FaultInjectingSerializer { ShouldFailOnSerialize = true };
        using var messageBus = GetMessageBus(o => { o.Serializer = faultSerializer; return o; });
        if (messageBus is null)
            return;

        try
        {
            await messageBus.SubscribeAsync<SimpleMessageA>(_ => { });

            // Act & Assert
            await Assert.ThrowsAsync<MessageBusException>(async () =>
                await messageBus.PublishAsync(new SimpleMessageA { Data = "test" }, cancellationToken: TestCancellationToken));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_AfterDispose_ThrowsMessageBusExceptionAsync()
    {
        // Arrange
        var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            await messageBus.DisposeAsync();

            // Act & Assert
            await Assert.ThrowsAsync<MessageBusException>(async () =>
                await messageBus.SubscribeAsync<SimpleMessageA>(_ => { }));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    /// <summary>
    /// Cancelling a subscription token should only remove that subscriber, not tear down
    /// the underlying transport (connections, channels, polling loops). Other active
    /// subscribers must continue to receive messages.
    /// </summary>
    public virtual async Task SubscribeAsync_CancelledToken_DoesNotTearDownInfrastructureAsync()
    {
        // Arrange
        var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
            var cancelledHandlerCount = new AsyncCountdownEvent(1);

            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                cancelledHandlerCount.Signal();
            }, cts.Token);

            await cts.CancelAsync();

            var activeHandlerReceived = new AsyncCountdownEvent(1);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Hello", msg.Data);
                activeHandlerReceived.Signal();
            }, TestCancellationToken);

            // Act
            await messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken);
            await activeHandlerReceived.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.Equal(0, activeHandlerReceived.CurrentCount);
            Assert.Equal(1, cancelledHandlerCount.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    /// <summary>
    /// Verifies that cancellation is surfaced as OperationCanceledException, not swallowed
    /// or wrapped in MessageBusException. This ensures callers can distinguish between
    /// cancellation and actual subscribe failures.
    /// </summary>
    public virtual async Task SubscribeAsync_WithCancellation_ThrowsOperationCanceledExceptionAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            // Act & Assert
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await messageBus.SubscribeAsync<SimpleMessageA>(_ => { }, cancellationToken: new CancellationToken(true)));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithDeserializationFailure_SkipsMessageAsync()
    {
        // Arrange
        var faultSerializer = new FaultInjectingSerializer { ShouldFailOnDeserialize = true };
        using var messageBus = GetMessageBus(o => { o.Serializer = faultSerializer; return o; });
        if (messageBus is null)
            return;

        long handlerInvocations = 0;

        try
        {
            await messageBus.SubscribeAsync<SimpleMessageA>(_ =>
            {
                Interlocked.Increment(ref handlerInvocations);
            });

            // Act
            await messageBus.PublishAsync(new SimpleMessageA { Data = "poison" }, cancellationToken: TestCancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(2), TestCancellationToken);

            // Assert
            Assert.Equal(0, handlerInvocations);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithValidThenPoisonedMessage_DeliversOnlyValidMessageAsync()
    {
        // Arrange
        var faultSerializer = new FaultInjectingSerializer();
        using var messageBus = GetMessageBus(o => { o.Serializer = faultSerializer; return o; });
        if (messageBus is null)
            return;

        long handlerInvocations = 0;
        var messageReceived = new AsyncAutoResetEvent(false);

        try
        {
            await messageBus.SubscribeAsync<SimpleMessageA>(_ =>
            {
                _logger.LogTrace("SimpleAMessage received");
                Interlocked.Increment(ref handlerInvocations);
                messageReceived.Set();
            });

            await messageBus.PublishAsync(new SimpleMessageA { Data = "valid" }, cancellationToken: TestCancellationToken);
            await messageReceived.WaitAsync(TestCancellationToken);
            Assert.Equal(1, handlerInvocations);

            faultSerializer.ShouldFailOnDeserialize = true;

            // Act
            await messageBus.PublishAsync(new SimpleMessageA { Data = "poison" }, cancellationToken: TestCancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(2), TestCancellationToken);

            // Assert
            Assert.Equal(1, handlerInvocations);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithDeliveryDelayExtension_DelaysDeliveryAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            await messageBus.SubscribeAsync<SimpleMessageA>(msg =>
            {
                Assert.Equal("Delayed", msg.Data);
                countdown.Signal();
            }, TestCancellationToken).AnyContext();

            // Allow subscription to propagate in distributed providers
            await Task.Delay(250, TestCancellationToken).AnyContext();

            // Act
            await messageBus.PublishAsync(new SimpleMessageA { Data = "Delayed" }, TimeSpan.FromSeconds(1), TestCancellationToken).AnyContext();

            // Assert - message should NOT be received immediately
            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await countdown.WaitAsync(TimeSpan.FromMilliseconds(250))).AnyContext();
            Assert.Equal(1, countdown.CurrentCount);

            // Assert - message SHOULD arrive after the delay
            await countdown.WaitAsync(TimeSpan.FromSeconds(10)).AnyContext();
            Assert.Equal(0, countdown.CurrentCount);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithUniqueId_PropagatesUniqueIdToSubscriberAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            string? receivedUniqueId = null;

            await messageBus.SubscribeAsync<IMessage<SimpleMessageA>>(msg =>
            {
                receivedUniqueId = msg.UniqueId;
                countdown.Signal();
            }, TestCancellationToken).AnyContext();

            // Act
            await messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }, new MessageOptions
            {
                UniqueId = "test-unique-123"
            }, TestCancellationToken).AnyContext();

            // Assert
            await countdown.WaitAsync(TimeSpan.FromSeconds(5)).AnyContext();
            Assert.Equal(0, countdown.CurrentCount);
            Assert.Equal("test-unique-123", receivedUniqueId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_ToRawIMessage_CanAccessAllPropertiesAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            string? receivedCorrelationId = null;
            string? receivedUniqueId = null;
            IDictionary<string, string>? receivedProperties = null;

            await messageBus.SubscribeAsync(msg =>
            {
                receivedCorrelationId = msg.CorrelationId;
                receivedUniqueId = msg.UniqueId;
                receivedProperties = msg.Properties;
                countdown.Signal();
            }, TestCancellationToken).AnyContext();

            // Act
            await messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }, new MessageOptions
            {
                CorrelationId = "corr-456",
                UniqueId = "unique-789",
                Properties = new Dictionary<string, string> { { "env", "test" }, { "version", "1.0" } }
            }, TestCancellationToken).AnyContext();

            // Assert
            await countdown.WaitAsync(TimeSpan.FromSeconds(5)).AnyContext();
            Assert.Equal(0, countdown.CurrentCount);
            Assert.Equal("corr-456", receivedCorrelationId);
            Assert.Equal("unique-789", receivedUniqueId);
            Assert.NotNull(receivedProperties);
            Assert.Equal("test", receivedProperties["env"]);
            Assert.Equal("1.0", receivedProperties["version"]);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithCancellationTokenHandler_ReceivesCancellationTokenAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            var countdown = new AsyncCountdownEvent(1);
            bool tokenWasCancelled = true;

            await messageBus.SubscribeAsync<SimpleMessageA>((msg, ct) =>
            {
                tokenWasCancelled = ct.IsCancellationRequested;
                countdown.Signal();
                return Task.CompletedTask;
            }, TestCancellationToken).AnyContext();

            // Act
            await messageBus.PublishAsync(new SimpleMessageA { Data = "Hello" }, cancellationToken: TestCancellationToken).AnyContext();

            // Assert
            await countdown.WaitAsync(TimeSpan.FromSeconds(5)).AnyContext();
            Assert.Equal(0, countdown.CurrentCount);
            Assert.False(tokenWasCancelled);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithActiveActivity_SetsCorrelationIdToTraceParentAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            var handled = await PublishAndHandleAsync(messageBus);

            // Assert
            string? traceParent = FindProperty(handled.Properties, "traceparent");
            Assert.NotNull(traceParent);
            Assert.Equal(traceParent, handled.CorrelationId);
            Assert.True(ActivityContext.TryParse(traceParent, null, out var parent));

            // A 13.0.x consumer does not read traceparent, it passes the correlation id as the parent id.
            using var consumer = collector.ProducerSource.StartActivity("HandleMessage", ActivityKind.Internal, parentId: handled.CorrelationId);
            Assert.NotNull(consumer);
            Assert.Equal(producer.TraceId, consumer.TraceId);
            Assert.Equal(parent.SpanId, consumer.ParentSpanId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithActiveActivity_WritesTraceParentPropertyAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            var handled = await PublishAndHandleAsync(messageBus);

            // Assert
            AssertTraceParent(FindProperty(handled.Properties, "traceparent"), producer.TraceId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithCallerCorrelationId_PreservesCorrelationIdAndWritesTraceParentAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions { CorrelationId = "order-42" });

            // Assert
            Assert.Equal("order-42", handled.CorrelationId);
            AssertTraceParent(FindProperty(handled.Properties, "traceparent"), producer.TraceId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithCallerTraceParent_DoesNotOverwriteAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);
            producer.TraceStateString = "ambient=1";
            var (traceParent, _, _) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                Properties = new Dictionary<string, string> { { "traceparent", traceParent } }
            });

            // Assert
            Assert.Equal(traceParent, FindProperty(handled.Properties, "traceparent"));
            Assert.Null(FindProperty(handled.Properties, "tracestate"));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithListener_CreatesProducerActivityAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions { UniqueId = "unique-1" });

            // Assert
            var publish = await collector.WaitForStoppedAsync(a => a.OperationName == "Publish" && a.TraceId == producer.TraceId);
            Assert.Equal(ActivityKind.Producer, publish.Kind);
            Assert.Equal(producer.SpanId, publish.ParentSpanId);
            Assert.Equal("send", publish.GetTagItem("messaging.operation.type"));
            Assert.Equal("publish", publish.GetTagItem("messaging.operation.name"));
            Assert.NotNull(publish.GetTagItem("messaging.system.name"));
            Assert.NotNull(publish.GetTagItem("messaging.destination.name"));
            Assert.Equal("unique-1", publish.GetTagItem("messaging.message.id"));
            Assert.Equal(publish.Id, publish.GetTagItem("messaging.message.conversation_id"));

            var context = AssertTraceParent(FindProperty(handled.Properties, "traceparent"), producer.TraceId);
            Assert.Equal(publish.SpanId, context.SpanId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithoutActivity_WritesNoTraceContextAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            Assert.Null(Activity.Current);

            // Act
            var handled = await PublishAndHandleAsync(messageBus);

            // Assert
            Assert.True(String.IsNullOrEmpty(handled.CorrelationId));
            Assert.Null(FindProperty(handled.Properties, "traceparent"));
            Assert.Null(FindProperty(handled.Properties, "tracestate"));
            Assert.Null(FindProperty(handled.Properties, "baggage"));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task PublishAsync_WithReusedOptions_DoesNotChangeCallerOptionsAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var options = new MessageOptions { Properties = new Dictionary<string, string> { { "tenant", "test-tenant" } } };
            var traceIds = new Dictionary<string, ActivityTraceId>();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, key =>
            {
                var producer = collector.ProducerSource.StartActivity("Producer-" + key);
                Assert.NotNull(producer);
                producer.TraceStateString = "vendor=" + key;
                traceIds[key] = producer.TraceId;
                return producer;
            }, ("first", options), ("second", options));

            // Assert
            Assert.Null(options.CorrelationId);
            var property = Assert.Single(options.Properties);
            Assert.Equal("tenant", property.Key);
            foreach (string key in traceIds.Keys)
            {
                string? traceParent = FindProperty(handled[key].Properties, "traceparent");
                AssertTraceParent(traceParent, traceIds[key]);
                Assert.Equal(traceParent, handled[key].CorrelationId);
                Assert.Equal("vendor=" + key, FindProperty(handled[key].Properties, "tracestate"));
            }
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithHierarchicalCorrelationId_ContinuesTraceAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            string correlationId = $"|{Guid.NewGuid():N}.1.";
            Assert.Null(Activity.Current);

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions { CorrelationId = correlationId });

            // Assert
            Assert.NotNull(handled.Activity);
            Assert.Equal("HandleMessage", handled.Activity.OperationName);
            Assert.Equal(correlationId, handled.Activity.ParentId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithInvalidTraceParent_StartsNewRootAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var traceId = ActivityTraceId.CreateRandom().ToHexString();
            var spanId = ActivitySpanId.CreateRandom().ToHexString();
            var invalidValues = new Dictionary<string, string>
            {
                ["uppercase"] = $"00-{traceId.ToUpperInvariant()}-{spanId.ToUpperInvariant()}-01",
                ["all-zero-trace"] = $"00-{new string('0', 32)}-{spanId}-01",
                ["all-zero-span"] = $"00-{traceId}-{new string('0', 16)}-01",
                ["reserved-version"] = $"ff-{traceId}-{spanId}-01",
                ["garbage"] = "not-a-trace-parent"
            };

            // Act
            var handled = await PublishAndHandleAsync(messageBus, invalidValues
                .Select(v => (v.Key, (MessageOptions?)new MessageOptions
                {
                    CorrelationId = "order-42",
                    Properties = new Dictionary<string, string> { { "traceparent", v.Value } }
                }))
                .ToArray());

            // Assert
            foreach (string key in invalidValues.Keys)
            {
                Assert.NotNull(handled[key].Activity);
                Assert.NotEqual(traceId, handled[key].Activity!.TraceId.ToHexString());
                Assert.False(handled[key].Activity!.HasRemoteParent, key);
            }
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithLegacyCorrelationIdOnly_ContinuesTraceAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, traceId, spanId) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions { CorrelationId = traceParent });

            // Assert
            Assert.NotNull(handled.Activity);
            Assert.Equal(traceId, handled.Activity.TraceId);
            Assert.Equal(spanId, handled.Activity.ParentSpanId);
            Assert.True(handled.Activity.HasRemoteParent);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithLegacyTraceStateKey_RestoresTraceStateAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, traceId, _) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                CorrelationId = traceParent,
                Properties = new Dictionary<string, string> { { "TraceState", "vendor=value" } }
            });

            // Assert
            Assert.NotNull(handled.Activity);
            Assert.Equal(traceId, handled.Activity.TraceId);
            Assert.Equal("vendor=value", handled.Activity.TraceStateString);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithLinkOnlyMode_StartsNewTraceWithLinkAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus(options =>
        {
            options.TraceContextMode = TraceContextMode.LinkOnly;
            return options;
        });
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, traceId, spanId) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                Properties = new Dictionary<string, string> { { "traceparent", traceParent } }
            });

            // Assert
            Assert.NotNull(handled.Activity);
            Assert.Equal(ActivityKind.Consumer, handled.Activity.Kind);
            Assert.NotEqual(traceId, handled.Activity.TraceId);
            Assert.False(handled.Activity.HasRemoteParent);
            Assert.Contains(handled.Activity.Links, l => l.Context.TraceId == traceId && l.Context.SpanId == spanId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithMixedCaseTraceParentKey_ContinuesTraceAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, traceId, spanId) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                Properties = new Dictionary<string, string> { { "TraceParent", traceParent } }
            });

            // Assert
            Assert.NotNull(handled.Activity);
            Assert.Equal(traceId, handled.Activity.TraceId);
            Assert.Equal(spanId, handled.Activity.ParentSpanId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithSampledOutFlag_StillContinuesTraceAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, traceId, spanId) = CreateTraceParent(sampled: false);

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                Properties = new Dictionary<string, string> { { "traceparent", traceParent } }
            });

            // Assert
            var sampled = Assert.Single(collector.SampledActivities, a => a.Name == "HandleMessage" && a.Parent.TraceId == traceId);
            Assert.Equal(ActivityTraceFlags.None, sampled.Parent.TraceFlags);
            Assert.True(sampled.Parent.IsRemote);
            Assert.NotNull(handled.Activity);
            Assert.Equal(traceId, handled.Activity.TraceId);
            Assert.Equal(spanId, handled.Activity.ParentSpanId);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithTraceContext_DoesNotTagTraceKeysAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, _, _) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                Properties = new Dictionary<string, string>
                {
                    { "traceparent", traceParent },
                    { "tracestate", "vendor=value" },
                    { "baggage", "key1=value1" },
                    { "Correlation-Context", "key2=value2" },
                    { "tenant", "test-tenant" }
                }
            });

            // Assert
            Assert.NotNull(handled.Activity);
            var tags = handled.Activity.TagObjects.Select(t => t.Key).ToList();
            Assert.Contains("tenant", tags);
            Assert.DoesNotContain(tags, t => String.Equals(t, "traceparent", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(tags, t => String.Equals(t, "tracestate", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(tags, t => String.Equals(t, "baggage", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(tags, t => String.Equals(t, "Correlation-Context", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithTraceParent_ContinuesProducerTraceAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, traceId, spanId) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                CorrelationId = "external-correlation",
                Properties = new Dictionary<string, string> { { "traceparent", traceParent } }
            });

            // Assert
            Assert.NotNull(handled.Activity);
            Assert.Equal("HandleMessage", handled.Activity.OperationName);
            Assert.Equal(ActivityKind.Consumer, handled.Activity.Kind);
            Assert.Equal(traceId, handled.Activity.TraceId);
            Assert.Equal(spanId, handled.Activity.ParentSpanId);
            Assert.True(handled.Activity.HasRemoteParent);
            Assert.Contains(handled.Activity.Links, l => l.Context.TraceId == traceId && l.Context.SpanId == spanId);
            Assert.NotNull(handled.Activity.GetTagItem("messaging.system.name"));
            Assert.Equal("process", handled.Activity.GetTagItem("messaging.operation.type"));
            Assert.Equal("external-correlation", handled.Activity.GetTagItem("messaging.message.conversation_id"));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithTraceParent_PassesRemoteParentToSamplerAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, traceId, spanId) = CreateTraceParent();

            // Act
            await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                Properties = new Dictionary<string, string> { { "traceparent", traceParent } }
            });

            // Assert
            var sampled = Assert.Single(collector.SampledActivities, a => a.Name == "HandleMessage" && a.Parent.TraceId == traceId);
            Assert.Equal(spanId, sampled.Parent.SpanId);
            Assert.True(sampled.Parent.IsRemote);
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    public virtual async Task SubscribeAsync_WithTraceStateAndBaggage_RoundTripsBothAsync()
    {
        // Arrange
        using var messageBus = GetMessageBus();
        if (messageBus is null)
            return;

        try
        {
            using var collector = new ActivityCollector();
            var (traceParent, _, _) = CreateTraceParent();

            // Act
            var handled = await PublishAndHandleAsync(messageBus, new MessageOptions
            {
                Properties = new Dictionary<string, string>
                {
                    { "traceparent", traceParent },
                    { "tracestate", "vendor=value" },
                    { "baggage", "key1=value1,key2=value2" }
                }
            });

            // Assert
            Assert.NotNull(handled.Activity);
            Assert.Equal("vendor=value", handled.Activity.TraceStateString);
            Assert.Equal("value1", handled.Activity.GetBaggageItem("key1"));
            Assert.Equal("value2", handled.Activity.GetBaggageItem("key2"));
        }
        finally
        {
            await CleanupMessageBusAsync(messageBus);
        }
    }

    protected static ActivityContext AssertTraceParent(string? traceParent, ActivityTraceId expectedTraceId)
    {
        Assert.True(ActivityContext.TryParse(traceParent, null, out var context), $"Invalid traceparent: {traceParent}");
        Assert.Equal(expectedTraceId, context.TraceId);
        return context;
    }

    protected static (string TraceParent, ActivityTraceId TraceId, ActivitySpanId SpanId) CreateTraceParent(bool sampled = true)
    {
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        return ($"00-{traceId.ToHexString()}-{spanId.ToHexString()}-{(sampled ? "01" : "00")}", traceId, spanId);
    }

    protected static string? FindProperty(IDictionary<string, string> properties, string key)
    {
        return properties.FirstOrDefault(p => String.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
    }

    protected Task<IReadOnlyDictionary<string, HandledMessage>> PublishAndHandleAsync(IMessageBus messageBus, params (string Key, MessageOptions? Options)[] messages)
    {
        return PublishAndHandleAsync(messageBus, _ => null, messages);
    }

    protected async Task<HandledMessage> PublishAndHandleAsync(IMessageBus messageBus, MessageOptions? options = null)
    {
        var handled = await PublishAndHandleAsync(messageBus, ("message", options));
        return handled["message"];
    }

    private async Task<IReadOnlyDictionary<string, HandledMessage>> PublishAndHandleAsync(IMessageBus messageBus, Func<string, Activity?> startProducer, params (string Key, MessageOptions? Options)[] messages)
    {
        var handled = new ConcurrentDictionary<string, HandledMessage>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await messageBus.SubscribeAsync<IMessage<SimpleMessageA>>(msg =>
        {
            handled[msg.Body.Data ?? String.Empty] = new HandledMessage(msg.CorrelationId, new Dictionary<string, string>(msg.Properties), Activity.Current);
            if (handled.Count == messages.Length)
                completed.TrySetResult();
        }, TestCancellationToken);

        await Task.Delay(100, TestCancellationToken);
        foreach (var (key, options) in messages)
        {
            using var producer = startProducer(key);
            await messageBus.PublishAsync(new SimpleMessageA { Data = key }, options, TestCancellationToken);
        }

        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
        return handled;
    }

    protected sealed record HandledMessage(string? CorrelationId, IDictionary<string, string> Properties, Activity? Activity);
}
