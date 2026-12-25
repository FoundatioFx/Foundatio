using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Foundatio.Utility;

internal static class TraceContext
{
    public const string TraceParentKey = "traceparent";
    public const string TraceStateKey = "tracestate";
    public const string BaggageKey = "baggage";

    // Baggage key written by DistributedContextPropagator.CreatePreW3CPropagator() when an application configures it.
    public const string LegacyBaggageKey = "Correlation-Context";

    public static void Inject(Activity? activity, IDictionary<string, string> properties)
    {
        Inject(activity, properties, DistributedContextPropagator.Current);
    }

    internal static void Inject(Activity? activity, IDictionary<string, string> properties, DistributedContextPropagator propagator)
    {
        if (activity is null || activity.IdFormat != ActivityIdFormat.W3C)
            return;

        // traceparent and tracestate describe one trace, so a caller supplied parent never gets the ambient trace state.
        propagator.Inject(activity, properties, ContainsKey(properties, TraceParentKey) ? SetBaggageIfAbsent : SetIfAbsent);
    }

    public static bool IsTraceContextKey(string key)
    {
        return String.Equals(key, TraceParentKey, StringComparison.OrdinalIgnoreCase)
            || String.Equals(key, TraceStateKey, StringComparison.OrdinalIgnoreCase)
            || String.Equals(key, BaggageKey, StringComparison.OrdinalIgnoreCase)
            || String.Equals(key, LegacyBaggageKey, StringComparison.OrdinalIgnoreCase);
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

            // The trace state belongs to the trace parent it arrived with, so it is dropped along with it.
            traceState = null;
        }

        // Foundatio 13.0 and earlier, and producers that only send a correlation header, carry the parent in the correlation id.
        if (!String.IsNullOrEmpty(correlationId) && ActivityContext.TryParse(correlationId, traceState, isRemote: true, out var legacyContext))
            return legacyContext;

        return null;
    }

    public static Activity? StartActivity(string name, ActivityKind kind, IDictionary<string, string>? properties, string? correlationId, ILogger logger, string? messageId)
    {
        if (!FoundatioDiagnostics.ActivitySource.HasListeners())
            return null;

        var parent = Extract(properties, correlationId, logger, messageId);
        if (parent is not { } parentContext)
        {
            if (!IsHierarchicalId(correlationId))
                return FoundatioDiagnostics.ActivitySource.StartActivity(name, kind);

            // A listener without a parent id sampler does not sample a string parent at all, so fall back to a new root.
            return FoundatioDiagnostics.ActivitySource.StartActivity(name, kind, parentId: correlationId)
                ?? FoundatioDiagnostics.ActivitySource.StartActivity(name, kind);
        }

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

    // Hierarchical activity ids always start with a pipe, any other correlation id is a business value and never a parent.
    private static bool IsHierarchicalId([NotNullWhen(true)] string? correlationId)
    {
        return correlationId is { Length: > 1 } && correlationId[0] == '|';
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

    private static void SetBaggageIfAbsent(object? carrier, string name, string value)
    {
        if (String.Equals(name, TraceParentKey, StringComparison.OrdinalIgnoreCase) || String.Equals(name, TraceStateKey, StringComparison.OrdinalIgnoreCase))
            return;

        SetIfAbsent(carrier, name, value);
    }

    private static void SetIfAbsent(object? carrier, string name, string value)
    {
        if (carrier is not IDictionary<string, string> properties || String.IsNullOrEmpty(value) || ContainsKey(properties, name))
            return;

        properties[name] = value;
    }

    private static bool ContainsKey(IDictionary<string, string> properties, string name)
    {
        foreach (string key in properties.Keys)
        {
            if (String.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
