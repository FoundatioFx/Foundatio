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

    public static Activity? StartActivity(string name, ActivityKind kind, IDictionary<string, string>? properties, string? correlationId, ILogger logger, string? messageId)
    {
        var parent = Extract(properties, correlationId, logger, messageId);
        if (parent is not { } parentContext)
            return FoundatioDiagnostics.ActivitySource.StartActivity(name, kind);

        var activity = FoundatioDiagnostics.ActivitySource.StartActivity(name, kind, parentContext);
        if (activity is not null)
            ApplyBaggage(activity, properties);

        return activity;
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
