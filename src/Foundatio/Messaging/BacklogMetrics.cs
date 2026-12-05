using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Outbox;
using Foundatio.Utility;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foundatio.Messaging;

/// <summary>
/// Counts the sources of <see cref="BacklogMetricsOptions"/> every interval while the host runs, for the backlog
/// gauges, which report the latest counts when they are observed instead of reading the broker then.
/// </summary>
internal sealed class BacklogMetrics : BackgroundService
{
    // The longest one count may take before it is given up for this interval.
    private static readonly TimeSpan MaxCountTime = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<BacklogMetrics, byte> Running = new();

    internal static readonly ObservableGauge<long> Messages = FoundatioDiagnostics.Meter.CreateObservableGauge("foundatio.messaging.source.messages", ObserveMessages, "{message}",
        "Messages in a queue or durable subscription, by foundatio.message.state (queued, delayed, in_flight, dead_lettered), as its broker last reported them");

    internal static readonly ObservableGauge<double> OldestAge = FoundatioDiagnostics.Meter.CreateObservableGauge("foundatio.messaging.source.oldest_age", ObserveOldestAge, "s",
        "How long the longest-waiting queued message of a queue or durable subscription has been ready; 0 when none is queued, and not reported where the transport cannot tell");

    internal static readonly ObservableGauge<long> OutboxMessages = FoundatioDiagnostics.Meter.CreateObservableGauge("foundatio.messaging.outbox.messages", ObserveOutboxMessages, "{message}",
        "Messages in the transactional outbox, by foundatio.message.state: pending (committed, not sent yet) and parked (can never be sent)");

    internal static readonly ObservableGauge<double> OutboxOldestAge = FoundatioDiagnostics.Meter.CreateObservableGauge("foundatio.messaging.outbox.oldest_age", ObserveOutboxOldestAge, "s",
        "How long the oldest pending message of the transactional outbox has waited to be sent; 0 when none is pending");

    private readonly IMessageAdmin _admin;
    private readonly MessagingRuntime _runtime;
    private readonly OutboxDispatcher? _outbox;
    private readonly BacklogMetricsOptions _options;
    private readonly ILogger _logger;
    private volatile IReadOnlyList<Counted> _counted = [];
    private List<CountedSource> _sources = [];
    private volatile OutboxStats? _outboxStats;

    public BacklogMetrics(IMessageAdmin admin, MessagingRuntime runtime, IOptions<BacklogMetricsOptions> options, OutboxDispatcher? outbox = null)
    {
        _admin = admin;
        _runtime = runtime;
        _outbox = outbox;
        _options = options.Value;
        _options.Validate();
        _logger = runtime.LoggerFactory.CreateLogger<BacklogMetrics>();
    }

    /// <summary>Resolves the sources before counting starts, so one that can't be named fails the host's start.</summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _sources = GetSources().Select(source => new CountedSource(source, CreateTags(source), _runtime.GetTransport(source).Capabilities.ReportsOldestQueuedAt)).ToList();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var sources = _sources;
        _logger.LogDebug("Counting the backlog of {Count} sources every {Interval}", sources.Count, _options.Interval);

        Running.TryAdd(this, 0);
        try
        {
            using var timer = new PeriodicTimer(_options.Interval, _runtime.TimeProvider);
            do
            {
                var counting = CountOutboxAsync(stoppingToken);
                _counted = await CountAsync(sources, stoppingToken).AnyContext();
                _outboxStats = await counting.AnyContext();
            } while (await timer.WaitForNextTickAsync(stoppingToken).AnyContext());
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            Running.TryRemove(this, out _);
        }
    }

    /// <summary>The sources of this process's handlers, of those RunHandlersWhere leaves out, and those the options add, each once.</summary>
    private List<MessageSource> GetSources()
    {
        return _admin.GetSources()
            .Concat(_runtime.LeftOutSources)
            .Concat(_options.Sources.Select(resolve => resolve(_admin)))
            .DistinctBy(s => s.ToString())
            .ToList();
    }

    private TagList CreateTags(MessageSource source)
    {
        var tags = new TagList
        {
            { MessagingInstruments.System, _admin.GetTransportName(source) },
            { MessagingInstruments.DestinationName, source.Topic ?? source.Name },
            { MessagingInstruments.SourceKind, MessagingInstruments.GetSourceKind(source) }
        };
        if (source.Kind == MessageSourceKind.Subscription)
            tags.Add(MessagingInstruments.SubscriptionName, source.Name);

        return tags;
    }

    private async Task<IReadOnlyList<Counted>> CountAsync(List<CountedSource> sources, CancellationToken stoppingToken)
    {
        var timeout = _options.Interval < MaxCountTime ? _options.Interval : MaxCountTime;
        var counted = await Task.WhenAll(sources.Select(async source =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            cancellation.CancelAfter(timeout);
            try
            {
                return await _admin.GetStatsAsync(source.Source, cancellation.Token).AnyContext() is { } stats ? new Counted(stats, source) : null;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not count the messages of {Source} for the backlog metrics; it reports none until the next count", source.Source);
                return null;
            }
        })).AnyContext();

        return counted.OfType<Counted>().ToList();
    }

    /// <summary>The outbox's counts, or null without an outbox or when counting failed.</summary>
    private async Task<OutboxStats?> CountOutboxAsync(CancellationToken stoppingToken)
    {
        if (_outbox is null)
            return null;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cancellation.CancelAfter(_options.Interval < MaxCountTime ? _options.Interval : MaxCountTime);
        try
        {
            return await _outbox.Store.GetStatsAsync(cancellation.Token).AnyContext();
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not count the messages of the outbox for the backlog metrics; it reports none until the next count");
            return null;
        }
    }

    private static IEnumerable<Measurement<long>> ObserveOutboxMessages()
    {
        foreach (var metrics in Running.Keys)
        {
            if (metrics._outboxStats is not { } stats)
                continue;

            yield return new Measurement<long>(stats.Pending, new KeyValuePair<string, object?>(MessagingInstruments.MessageState, "pending"));
            yield return new Measurement<long>(stats.Parked, new KeyValuePair<string, object?>(MessagingInstruments.MessageState, "parked"));
        }
    }

    private static IEnumerable<Measurement<double>> ObserveOutboxOldestAge()
    {
        foreach (var metrics in Running.Keys)
        {
            if (metrics._outboxStats is not { } stats)
                continue;

            double age = stats is { Pending: > 0, OldestPendingAt: { } oldest } ? Math.Max(0, (metrics._runtime.TimeProvider.GetUtcNow() - oldest).TotalSeconds) : 0;
            yield return new Measurement<double>(age);
        }
    }

    private static IEnumerable<Measurement<long>> ObserveMessages()
    {
        foreach (var metrics in Running.Keys)
        {
            foreach (var (stats, (_, tags, _)) in metrics._counted)
            {
                if (stats.Queued is { } queued)
                    yield return Measure(queued, tags, "queued");
                if (stats.Delayed is { } delayed)
                    yield return Measure(delayed, tags, "delayed");
                if (stats.InFlight is { } inFlight)
                    yield return Measure(inFlight, tags, "in_flight");
                if (stats.DeadLettered is { } deadLettered)
                    yield return Measure(deadLettered, tags, "dead_lettered");
            }
        }

        static Measurement<long> Measure(long value, TagList tags, string state)
        {
            tags.Add(MessagingInstruments.MessageState, state);
            return new Measurement<long>(value, tags);
        }
    }

    private static IEnumerable<Measurement<double>> ObserveOldestAge()
    {
        foreach (var metrics in Running.Keys)
        {
            var now = metrics._runtime.TimeProvider.GetUtcNow();
            foreach (var (stats, (_, tags, reportsAge)) in metrics._counted)
            {
                if (!reportsAge)
                    continue;

                if (stats.Queued == 0)
                    yield return new Measurement<double>(0, tags);
                else if (stats is { Queued: > 0, OldestQueuedAt: { } oldest })
                    yield return new Measurement<double>(Math.Max(0, (now - oldest).TotalSeconds), tags);
            }
        }
    }

    /// <summary>A counted source, the attributes its measurements carry, and whether its transport dates its queued messages.</summary>
    private sealed record CountedSource(MessageSource Source, TagList Tags, bool ReportsAge);

    /// <summary>A source's latest counts.</summary>
    private sealed record Counted(MessageSourceStats Stats, CountedSource Source);
}
