using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Foundatio.Tests.Utility;

/// <summary>
/// Records Foundatio activities for tracing tests. Listeners are process wide and tests run in parallel,
/// so tests should filter the recorded activities by the trace id of the activity they started.
/// Producer activities that would start a new trace are not sampled, so a message published outside of any
/// trace carries no trace context even while other tests are recording.
/// </summary>
public sealed class ActivityCollector : IDisposable
{
    public const string FoundatioSourceName = "Foundatio";
    public const string ProducerSourceName = "Foundatio.TestHarness.Producer";

    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<SampledActivity> _sampled = new();
    private readonly ConcurrentQueue<Activity> _stopped = new();

    public ActivityCollector(ActivitySamplingResult samplingResult = ActivitySamplingResult.AllDataAndRecorded)
    {
        ProducerSource = new ActivitySource(ProducerSourceName);
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FoundatioSourceName || source.Name == ProducerSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
            {
                _sampled.Enqueue(new SampledActivity(options.Name, options.Kind, options.Parent));
                return options.Kind == ActivityKind.Producer && options.Parent == default ? ActivitySamplingResult.None : samplingResult;
            },
            // Needed for hierarchical parent ids, a string parent is only sampled through this callback.
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => samplingResult,
            ActivityStopped = activity => _stopped.Enqueue(activity)
        };

        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>
    /// Source for activities that stand in for the producer side of a message, started outside of Foundatio.
    /// </summary>
    public ActivitySource ProducerSource { get; }

    public IReadOnlyCollection<SampledActivity> SampledActivities => _sampled.ToArray();

    public IReadOnlyCollection<Activity> StoppedActivities => _stopped.ToArray();

    public async Task<Activity> WaitForStoppedAsync(Func<Activity, bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            var match = _stopped.FirstOrDefault(predicate);
            if (match is not null)
                return match;

            await Task.Delay(10);
        }

        throw new TimeoutException("No stopped activity matched the predicate");
    }

    public void Dispose()
    {
        _listener.Dispose();
        ProducerSource.Dispose();
    }

    public record SampledActivity(string Name, ActivityKind Kind, ActivityContext Parent);
}
