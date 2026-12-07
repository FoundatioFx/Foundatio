using System;
using System.Collections.Generic;

namespace Foundatio.Messaging;

/// <summary>
/// Settings for <see cref="FoundatioMessagingBuilder.AddBacklogMetrics"/>: which queues and durable subscriptions it
/// counts, and how often.
/// </summary>
public sealed class BacklogMetricsOptions
{
    /// <summary>
    /// How often every source is counted. Defaults to 15 seconds. Each count is one <see cref="IMessageAdmin.GetStatsAsync"/>
    /// call per source, which is one or a few round trips to the broker, so don't set it much shorter than your metrics
    /// are scraped or exported.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether to count the queues and durable subscriptions of the handlers <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/>
    /// leaves out of this process. By default (null) only a process that runs none of the registered handlers counts
    /// them, such as the web app of a web and workers split, so that workers which each run a group of handlers don't
    /// all count every source: their counts are the same, and each costs broker calls (two per source on SQS). Set it
    /// to true in one process that always runs when no process runs none, so a source whose workers are scaled to zero
    /// is still counted; set it to false to count only this process's own sources and those added here.
    /// </summary>
    public bool? CountLeftOut { get; set; }

    /// <summary>Sources counted besides those of this process's handlers, resolved when the host starts.</summary>
    internal List<Func<IMessageAdmin, MessageSource>> Sources { get; } = [];

    /// <summary>
    /// Also counts the queue messages of type <typeparamref name="T"/> are sent to, such as one this process sends to
    /// and another runs, so an autoscaler can start the other from zero.
    /// </summary>
    public BacklogMetricsOptions AddQueue<T>() where T : class => AddQueue(typeof(T));

    /// <summary>Like <see cref="AddQueue{T}"/>, for a message type found at runtime.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="messageType"/> is null.</exception>
    public BacklogMetricsOptions AddQueue(Type messageType)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        Sources.Add(admin => admin.GetQueue(messageType));
        return this;
    }

    /// <summary>
    /// Also counts the durable subscription named <paramref name="name"/> to the topic messages of type
    /// <typeparamref name="T"/> are published to; by default this service's (see <see cref="IMessageAdmin.GetSubscription{T}"/>).
    /// </summary>
    public BacklogMetricsOptions AddSubscription<T>(string? name = null) where T : class => AddSubscription(typeof(T), name);

    /// <summary>Like <see cref="AddSubscription{T}"/>, for a message type found at runtime.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="messageType"/> is null.</exception>
    public BacklogMetricsOptions AddSubscription(Type messageType, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        Sources.Add(admin => admin.GetSubscription(messageType, name));
        return this;
    }

    /// <summary>Also counts <paramref name="source"/>, a queue or durable subscription named as <see cref="IMessageAdmin"/> names them.</summary>
    public BacklogMetricsOptions AddSource(MessageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind is not (MessageSourceKind.Queue or MessageSourceKind.Subscription))
            throw new ArgumentException($"Only queues and durable subscriptions are counted; {source} is a {source.Kind} source.", nameof(source));

        Sources.Add(_ => source);
        return this;
    }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Interval, TimeSpan.Zero, nameof(Interval));
    }
}
