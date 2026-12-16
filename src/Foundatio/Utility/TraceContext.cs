using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Foundatio.Utility;

internal static class TraceContext
{
    public const string TraceParentKey = "traceparent";
    public const string TraceStateKey = "tracestate";
    public const string BaggageKey = "baggage";

    public static string? GetCorrelationId(Activity? activity)
    {
        if (activity is null)
            return null;

        return activity.IdFormat == ActivityIdFormat.W3C ? activity.TraceId.ToHexString() : activity.Id;
    }

    public static void Inject(Activity? activity, IDictionary<string, string> properties)
    {
        if (activity is null || activity.IdFormat != ActivityIdFormat.W3C)
            return;

        DistributedContextPropagator.Current.Inject(activity, properties, SetIfAbsent);
    }

    public static bool IsTraceContextKey(string key)
    {
        return String.Equals(key, TraceParentKey, StringComparison.OrdinalIgnoreCase)
            || String.Equals(key, TraceStateKey, StringComparison.OrdinalIgnoreCase)
            || String.Equals(key, BaggageKey, StringComparison.OrdinalIgnoreCase);
    }

    public static ActivityContext? Extract(IEnumerable<KeyValuePair<string, string>>? properties, string? correlationId, ILogger logger, string? messageId)
    {
        string? traceState = Find(properties, TraceStateKey);

        string? traceParent = Find(properties, TraceParentKey);
        if (!String.IsNullOrEmpty(traceParent))
        {
            if (ActivityContext.TryParse(traceParent, traceState, isRemote: true, out var context))
                return context;

            logger.LogDebug("Ignoring invalid trace parent on message {MessageId}", messageId);
        }

        return LegacyTraceContext.TryGetParent(correlationId, traceState);
    }

    public static Activity? StartConsumerActivity(string name, TraceContextMode mode, IDictionary<string, string>? properties, string? correlationId, ILogger logger, string? messageId)
    {
        var producerContext = Extract(properties, correlationId, logger, messageId);
        var ambientContext = Activity.Current?.Context ?? default;

        var links = new List<ActivityLink>(2);
        ActivityContext parentContext = default;
        if (producerContext is { } producer)
        {
            links.Add(new ActivityLink(producer));
            if (mode == TraceContextMode.ParentAndLink)
            {
                parentContext = producer;
                if (ambientContext != default && !IsSameSpan(ambientContext, producer))
                    links.Add(new ActivityLink(ambientContext));
            }
        }

        var activity = FoundatioDiagnostics.ActivitySource.StartActivity(name, ActivityKind.Consumer, parentContext, links: links);
        if (activity is not null && parentContext != default)
            ApplyBaggage(activity, properties);

        return activity;
    }

    public static void Enrich(Activity activity, string system, string operationType, string operationName, string? destination, string? messageId, string? conversationId)
    {
        if (!activity.IsAllDataRequested)
            return;

        activity.AddTag("messaging.system.name", system);
        activity.AddTag("messaging.operation.type", operationType);
        activity.AddTag("messaging.operation.name", operationName);

        if (!String.IsNullOrEmpty(destination))
            activity.AddTag("messaging.destination.name", destination);

        if (!String.IsNullOrEmpty(messageId))
            activity.AddTag("messaging.message.id", messageId);

        if (!String.IsNullOrEmpty(conversationId))
            activity.AddTag("messaging.message.conversation_id", conversationId);
    }

    private static bool IsSameSpan(ActivityContext first, ActivityContext second)
    {
        return first.TraceId == second.TraceId && first.SpanId == second.SpanId;
    }

    internal static string? Find(IEnumerable<KeyValuePair<string, string>>? properties, string key)
    {
        if (properties is null)
            return null;

        string? caseInsensitiveMatch = null;
        foreach (var property in properties)
        {
            if (String.IsNullOrEmpty(property.Value))
                continue;

            if (String.Equals(property.Key, key, StringComparison.Ordinal))
                return property.Value;

            if (String.Equals(property.Key, key, StringComparison.OrdinalIgnoreCase))
                caseInsensitiveMatch = property.Value;
        }

        return caseInsensitiveMatch;
    }

    private static void ApplyBaggage(Activity activity, IDictionary<string, string>? properties)
    {
        if (properties is null || properties.Count == 0)
            return;

        var baggage = DistributedContextPropagator.Current.ExtractBaggage(properties, GetProperty);
        if (baggage is null)
            return;

        foreach (var item in baggage)
            activity.AddBaggage(item.Key, item.Value);
    }

    private static void GetProperty(object? carrier, string name, out string? value, out IEnumerable<string>? values)
    {
        value = Find(carrier as IEnumerable<KeyValuePair<string, string>>, name);
        values = null;
    }

    private static void SetIfAbsent(object? carrier, string name, string value)
    {
        if (carrier is not IDictionary<string, string> properties || String.IsNullOrEmpty(value))
            return;

        foreach (string key in properties.Keys)
        {
            if (String.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return;
        }

        properties[name] = value;
    }
}
