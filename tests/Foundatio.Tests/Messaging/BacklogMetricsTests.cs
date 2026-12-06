using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foundatio.Tests.Messaging;

public class BacklogMetricsTests : TestWithLoggingBase
{
    public BacklogMetricsTests(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task AddBacklogMetrics_WithHandledAndSentOnlyQueues_ReportsTheCountsOfBoth()
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .MapMessage<BacklogWork>("backlog.work")
            .MapMessage<BacklogExport>("backlog.export")
            .AddConsumer<BacklogWork>((_, _, ct) => gate.Task.WaitAsync(ct), new HandlerOptions { MaxConcurrency = 1 })
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.AddQueue<BacklogExport>();
            }));

        // Act
        await host.Client.SendAsync(new BacklogWork(1), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new BacklogWork(2), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new BacklogWork(3), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new BacklogExport(1), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new BacklogExport(2), cancellationToken: TestCancellationToken);

        // Assert
        var observed = await ObserveUntilAsync(o => o.Count("backlog.export", "queued") == 2 && o.Count("backlog.work", "queued") + o.Count("backlog.work", "in_flight") == 3 && o.Count("backlog.work", "in_flight") >= 1);
        Assert.Equal(0, observed.Count("backlog.export", "dead_lettered"));
        Assert.Equal(0, observed.Count("backlog.export", "delayed"));
        Assert.InRange(observed.Age("backlog.export")!.Value, 0, 60);
        var tags = observed.Messages.First(m => m.Destination == "backlog.export").Tags;
        Assert.Equal("inmemory", tags["messaging.system"]);
        Assert.Equal("queue", tags["foundatio.source.kind"]);
        gate.SetResult();
    }

    [Fact]
    public async Task AddBacklogMetrics_WithHandlersRunHandlersWhereLeavesOut_ReportsTheirQueuesAndSubscriptions()
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .MapMessage<BacklogWork>("backlog.left-out-work")
            .MapMessage<BacklogEvent>("backlog.left-out-event")
            .AddConsumer<BacklogWork>((_, _, _) => Task.CompletedTask)
            .AddSubscriber<BacklogEvent>((_, _, _) => Task.CompletedTask)
            .RunHandlersWhere((_, _) => false)
            .AddBacklogMetrics(b => b.Interval = TimeSpan.FromMilliseconds(50)));

        // Act
        await host.Client.SendAsync(new BacklogWork(1), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new BacklogWork(2), cancellationToken: TestCancellationToken);

        // Assert
        var observed = await ObserveUntilAsync(o => o.Count("backlog.left-out-work", "queued") == 2 && o.Messages.Any(m => m.Destination == "backlog.left-out-event"));
        Assert.Equal("subscription", observed.Messages.First(m => m.Destination == "backlog.left-out-event").Tags["foundatio.source.kind"]);
    }

    /// <summary>
    /// The sources of the handlers RunHandlersWhere leaves out are counted, by default, only in a process that runs none
    /// of the registered handlers, such as the web app, so workers that each run a group don't all count every queue.
    /// </summary>
    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public async Task AddBacklogMetrics_WithHandlersRunHandlersWhereLeavesOut_CountsTheirSourcesWhereCountLeftOutSays(bool? countLeftOut, bool runsNone, bool countsLeftOut)
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport();
        string suffix = $"{countLeftOut}-{runsNone}".ToLowerInvariant();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .MapMessage<BacklogWork>($"backlog.run-work-{suffix}")
            .MapMessage<BacklogExport>($"backlog.left-out-export-{suffix}")
            .MapMessage<BacklogUndated>($"backlog.marker-{suffix}")
            .AddConsumer<BacklogWork>((_, _, _) => Task.CompletedTask)
            .AddConsumer<BacklogExport>((_, _, _) => Task.CompletedTask)
            .RunHandlersWhere((_, handler) => !runsNone && handler.MessageType == typeof(BacklogWork))
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.CountLeftOut = countLeftOut;
                b.AddQueue<BacklogUndated>();
            }));

        // Act
        var observed = await ObserveUntilAsync(o => o.Messages.Any(m => m.Destination == $"backlog.marker-{suffix}"));

        // Assert
        Assert.Equal(countsLeftOut, observed.Messages.Any(m => m.Destination == $"backlog.left-out-export-{suffix}"));
        Assert.Equal(!runsNone || countsLeftOut, observed.Messages.Any(m => m.Destination == $"backlog.run-work-{suffix}"));
    }

    [Fact]
    public async Task AddBacklogMetrics_WithAnEmptySubscription_ReportsZeroCountsAndAge()
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .MapMessage<BacklogEvent>("backlog.event")
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.AddSubscription<BacklogEvent>("billing");
            }));

        // Act
        var observed = await ObserveUntilAsync(o => o.Messages.Any(m => m.Destination == "backlog.event"));

        // Assert
        var queued = observed.Messages.Single(m => m.Destination == "backlog.event" && m.State == "queued");
        Assert.Equal(0, queued.Value);
        Assert.Equal("billing", queued.Tags["messaging.destination.subscription.name"]);
        Assert.Equal("subscription", queued.Tags["foundatio.source.kind"]);
        Assert.Equal(0, observed.Age("backlog.event"));
    }

    [Fact]
    public async Task AddBacklogMetrics_OnATransportThatCannotDateItsMessages_ReportsNoAgeEmptyOrNot()
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport(new TransportCapabilities { MaxDelay = null, ReportsOldestQueuedAt = false });
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .MapMessage<BacklogUndated>("backlog.undated")
            .MapMessage<BacklogEvent>("backlog.undated-event")
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.AddQueue<BacklogUndated>();
                b.AddSubscription<BacklogEvent>("billing");
            }));

        // Act
        await host.Client.SendAsync(new BacklogUndated(1), cancellationToken: TestCancellationToken);
        await host.Client.SendAsync(new BacklogUndated(2), cancellationToken: TestCancellationToken);

        // Assert
        var observed = await ObserveUntilAsync(o => o.Count("backlog.undated", "queued") == 2 && o.Messages.Any(m => m.Destination == "backlog.undated-event"));
        Assert.Null(observed.Age("backlog.undated"));
        Assert.Null(observed.Age("backlog.undated-event"));
    }

    [Fact]
    public async Task AddBacklogMetrics_WithASourceThatCannotBeNamed_FailsToStart()
    {
        await using var transport = new InMemoryMessageTransport();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .UseMessageConventions(c => c.Queue = type => type == typeof(BacklogUndated) ? "not a name!" : null)
            .AddBacklogMetrics(b => b.AddQueue<BacklogUndated>())));

        Assert.Contains(nameof(BacklogUndated), error.Message);
    }

    [Fact]
    public async Task AddBacklogMetrics_AfterTheHostStops_ReportsNothing()
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport();
        await using (var host = await MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .MapMessage<BacklogStopped>("backlog.stopped")
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.AddQueue<BacklogStopped>();
            })))
        {
            await ObserveUntilAsync(o => o.Messages.Any(m => m.Destination == "backlog.stopped"));
        }

        // Act
        var observed = Observe();

        // Assert
        Assert.DoesNotContain(observed.Messages, m => m.Destination == "backlog.stopped");
        Assert.Null(observed.Age("backlog.stopped"));
    }

    /// <summary>
    /// Every process reports what only it knows, without <c>AddBacklogMetrics</c>: per source, the messages a handler
    /// is running (active) apart from those held in-process for a retry delay (held), which a broker counts alike as
    /// in flight. Summed across processes, active is what an autoscaler adds to the queued count.
    /// </summary>
    [Fact]
    public async Task ProcessingGauge_WithAHandlerRunningAndARetryHeld_ReportsThemApartInEveryProcess()
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport(new InMemoryMessageTransport().Capabilities with { MaxRetryDelay = TimeSpan.Zero });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var host = await MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .MapMessage<BacklogProcessing>("backlog.processing")
            .AddConsumer<BacklogProcessing>(async (message, context, ct) =>
            {
                if (message.Id == 1)
                    await gate.Task.WaitAsync(ct);
                else if (context.Attempt == 1)
                    context.Retry(TimeSpan.FromMinutes(1));
            }, new HandlerOptions { MaxConcurrency = 2 })))
        {
            // Act
            await host.Client.SendAsync(new BacklogProcessing(1), cancellationToken: TestCancellationToken);
            await host.Client.SendAsync(new BacklogProcessing(2), cancellationToken: TestCancellationToken);

            // Assert
            var observed = await ObserveUntilAsync(o => o.Count("backlog.processing", "active") == 1 && o.Count("backlog.processing", "held") == 1, Processing);
            Assert.Equal(0, observed.Count("backlog.processing", "buffered"));
            var tags = observed.Messages.First(m => m.Destination == "backlog.processing").Tags;
            Assert.Equal("inmemory", tags["messaging.system"]);
            Assert.Equal("queue", tags["foundatio.source.kind"]);
            var status = Assert.Single(host.Services.GetRequiredService<MessagingStatus>().GetProcessors());
            Assert.Equal(1, status.Active);
            Assert.Equal(1, status.Held);
            gate.SetResult();
        }

        Assert.DoesNotContain(Observe(Processing).Messages, m => m.Destination == "backlog.processing");
    }

    [Fact]
    public async Task AddBacklogMetrics_WithAnIntervalOfZero_FailsToStart()
    {
        await using var transport = new InMemoryMessageTransport();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MessagingTestHost.StartAsync(transport, Log, "backlog", m => m
            .AddBacklogMetrics(b => b.Interval = TimeSpan.Zero)));
    }

    [Fact]
    public void AddSource_WithAnInstanceSubscription_Throws()
    {
        var options = new BacklogMetricsOptions();

        Assert.Throws<ArgumentException>(() => options.AddSource(MessageSource.InstanceSubscription("backlog.topic", "instance")));
    }

    private const string Backlog = "foundatio.messaging.source.";
    private const string Processing = "foundatio.messaging.source.processing";

    private async Task<Observed> ObserveUntilAsync(Func<Observed, bool> condition, string instruments = Backlog)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
        while (true)
        {
            var observed = Observe(instruments);
            if (condition(observed))
                return observed;

            Assert.True(Stopwatch.GetTimestamp() < deadline, $"The backlog gauges did not report the expected counts in time: {String.Join(", ", observed.Messages.Select(m => $"{m.Destination} {m.State}={m.Value}"))}.");
            await Task.Delay(25, TestCancellationToken);
        }
    }

    /// <summary>Observes the gauges whose names start with <paramref name="instruments"/> once: by default the broker's counts, not this process's.</summary>
    private static Observed Observe(string instruments = Backlog)
    {
        var messages = new List<Measured>();
        var ages = new List<(string Destination, double Value)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == FoundatioDiagnostics.Meter.Name && instrument.Name.StartsWith(instruments, StringComparison.Ordinal)
                    && (instruments != Backlog || instrument.Name != Processing))
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var map = ToMap(tags);
            messages.Add(new Measured(map["messaging.destination.name"]!, map["foundatio.message.state"]!, value, map));
        });
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) => ages.Add((ToMap(tags)["messaging.destination.name"]!, value)));
        listener.Start();
        listener.RecordObservableInstruments();
        return new Observed(messages, ages);

        static Dictionary<string, string?> ToMap(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = new Dictionary<string, string?>();
            foreach (var tag in tags)
                map[tag.Key] = tag.Value?.ToString();

            return map;
        }
    }

    private sealed record Measured(string Destination, string State, long Value, Dictionary<string, string?> Tags);

    private sealed record Observed(List<Measured> Messages, List<(string Destination, double Value)> Ages)
    {
        public long Count(string destination, string state) => Messages.Where(m => m.Destination == destination && m.State == state).Sum(m => m.Value);

        public double? Age(string destination) => Ages.Where(a => a.Destination == destination).Select(a => (double?)a.Value).FirstOrDefault();
    }

    private sealed record BacklogWork(int Id);

    private sealed record BacklogExport(int Id);

    private sealed record BacklogEvent(int Id);

    private sealed record BacklogStopped(int Id);

    private sealed record BacklogUndated(int Id);

    private sealed record BacklogProcessing(int Id);
}
