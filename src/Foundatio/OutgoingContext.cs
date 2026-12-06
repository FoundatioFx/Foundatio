using System;
using System.Collections.Generic;

namespace Foundatio;

/// <summary>One send, publish or job enqueue on its way through <see cref="IOutgoingMiddleware"/>.</summary>
public sealed class OutgoingContext
{
    private string? _groupKey;

    internal OutgoingContext(OutgoingKind kind, IReadOnlyList<object> messages, string? jobName, object? arguments, IReadOnlyDictionary<string, string>? headers,
        string? groupKey, IServiceProvider services)
    {
        Kind = kind;
        Messages = messages;
        JobName = jobName;
        Arguments = arguments;
        HeaderValues = headers is { Count: > 0 } ? new Dictionary<string, string>(headers, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
        _groupKey = groupKey;
        Services = services;
    }

    /// <summary>Whether the call sends, publishes or enqueues.</summary>
    public OutgoingKind Kind { get; }

    /// <summary>The messages of a send or publish, one for a single message; empty for a job enqueue.</summary>
    public IReadOnlyList<object> Messages { get; }

    /// <summary>The name of the job a call enqueues, or null for a send or publish.</summary>
    public string? JobName { get; }

    /// <summary>The arguments of the job a call enqueues, or null for a job without arguments and for a send or publish.</summary>
    public object? Arguments { get; }

    /// <summary>
    /// The headers every message of the call, or the job, is sent or enqueued with: the caller's
    /// <see cref="Messaging.DeliveryOptions.Headers"/> or <see cref="Jobs.EnqueueOptions.Headers"/>, which a middleware
    /// may add to or change. The names Foundatio sets on messages (<see cref="Messaging.KnownHeaders"/>) are rejected
    /// as they are from the caller.
    /// </summary>
    public IDictionary<string, string> Headers => HeaderValues;

    /// <summary><see cref="Headers"/>, which the call copies into each message or the job.</summary>
    internal Dictionary<string, string> HeaderValues { get; }

    /// <summary>
    /// The group key of every message of a send or publish that a <see cref="Messaging.MessageKeys"/> selector gives
    /// none of its own: the caller's <see cref="Messaging.DeliveryOptions.GroupKey"/>, which a middleware may set or
    /// change, for example to the tenant of the caller's scope (<c>context.GroupKey ??= tenant.TenantId</c>), so that
    /// every message is grouped by tenant without each call site passing it. Up to 128 characters. Always null for a
    /// job enqueue, which has no group key.
    /// </summary>
    /// <exception cref="InvalidOperationException">Set on a job enqueue.</exception>
    public string? GroupKey
    {
        get => _groupKey;
        set
        {
            if (Kind == OutgoingKind.Enqueue)
                throw new InvalidOperationException($"Job {JobName} is being enqueued, and jobs have no group key. Set GroupKey only for sends and publishes (OutgoingContext.Kind).");

            _groupKey = value;
        }
    }

    /// <summary>
    /// The caller's DI scope: the one the <see cref="Messaging.IMessageClient"/> or <see cref="Jobs.IJobClient"/> was
    /// resolved from, else that of the message handler or job making the call, else a scope created for the call.
    /// </summary>
    public IServiceProvider Services { get; }
}
