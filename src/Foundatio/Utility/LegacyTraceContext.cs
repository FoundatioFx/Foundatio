using System;
using System.Diagnostics;

namespace Foundatio.Utility;

/// <summary>
/// Reads trace context from the pre-W3C Foundatio format, where the producer's <see cref="Activity.Id"/>
/// was sent as the correlation id. It also covers external producers that only send a correlation header.
/// </summary>
internal static class LegacyTraceContext
{
    public static ActivityContext? TryGetParent(string? correlationId, string? traceState)
    {
        // TODO(v14): remove legacy trace fallback, see https://github.com/FoundatioFx/Foundatio/issues/623
        if (String.IsNullOrEmpty(correlationId))
            return null;

        return ActivityContext.TryParse(correlationId, traceState, isRemote: true, out var context) ? context : null;
    }
}
