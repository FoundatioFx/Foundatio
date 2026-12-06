using System;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace Foundatio;

public static class FoundatioDiagnostics
{
    internal static readonly AssemblyName AssemblyName = typeof(FoundatioDiagnostics).Assembly.GetName();
    internal static readonly string AssemblyVersion = typeof(FoundatioDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? AssemblyName.Version?.ToString() ?? "0.0.0";
    public static readonly ActivitySource ActivitySource = new(AssemblyName.Name ?? "Foundatio", AssemblyVersion);
    public static readonly Meter Meter = new("Foundatio", AssemblyVersion);

    /// <summary>
    /// Starts the text of every SQL statement Foundatio runs on a timer rather than for your code: the polls of the
    /// outbox dispatcher, the SQL Server job store and the SQL Server transport, and their sweeps and heartbeats. Each
    /// process runs them about once a second even when idle, so a database tracing integration records a span for each;
    /// filter them with <see cref="IsBackgroundCommand"/>. They also show up under this comment in Query Store.
    /// </summary>
    public const string BackgroundCommandTag = "/* foundatio:background */";

    /// <summary>
    /// Whether <paramref name="command"/>, a <see cref="DbCommand"/> or its text, is one Foundatio runs on a timer (see
    /// <see cref="BackgroundCommandTag"/>), for the command filter of a database tracing integration:
    /// <c>AddSqlClientInstrumentation(o => o.Filter = command => !FoundatioDiagnostics.IsBackgroundCommand(command))</c>.
    /// </summary>
    public static bool IsBackgroundCommand(object? command)
    {
        string? text = command switch
        {
            DbCommand dbCommand => dbCommand.CommandText,
            string commandText => commandText,
            _ => null
        };

        return text is not null && text.StartsWith(BackgroundCommandTag, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sets the activity status to Error and records the exception details.
    /// </summary>
    /// <param name="activity">The activity to set error status on.</param>
    /// <param name="exception">The exception that caused the error (optional).</param>
    /// <param name="message">A custom error message (optional, defaults to exception message).</param>
    public static void SetErrorStatus(this Activity activity, Exception? exception = null, string? message = null)
    {
        if (activity is null)
            return;

        activity.SetStatus(ActivityStatusCode.Error, message ?? exception?.Message);

        if (exception is not null)
            activity.AddException(exception);
    }
}

#if !NET10_0_OR_GREATER
internal static class ActivityAddExceptionPolyfill
{
    private const string ExceptionEventName = "exception";
    private const string ExceptionMessageTag = "exception.message";
    private const string ExceptionStackTraceTag = "exception.stacktrace";
    private const string ExceptionTypeTag = "exception.type";

    /// <summary>
    /// Polyfill for Activity.AddException available in .NET 10+.
    /// Add an <see cref="ActivityEvent" /> containing exception information to the <see cref="Activity.Events" /> list.
    /// </summary>
    /// <param name="activity">The activity to record the exception on.</param>
    /// <param name="exception">The exception to add to the attached events list.</param>
    /// <param name="tags">The tags to add to the exception event.</param>
    /// <param name="timestamp">The timestamp to add to the exception event.</param>
    /// <returns><see langword="this" /> for convenient chaining.</returns>
    public static Activity AddException(this Activity activity, Exception exception, in TagList tags = default, DateTimeOffset timestamp = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(exception);

        var exceptionTags = new ActivityTagsCollection();

        for (int i = 0; i < tags.Count; i++)
            exceptionTags.Add(tags[i]);

        if (!exceptionTags.ContainsKey(ExceptionMessageTag))
            exceptionTags.Add(ExceptionMessageTag, exception.Message);

        if (!exceptionTags.ContainsKey(ExceptionStackTraceTag))
            exceptionTags.Add(ExceptionStackTraceTag, exception.ToString());

        if (!exceptionTags.ContainsKey(ExceptionTypeTag))
            exceptionTags.Add(ExceptionTypeTag, exception.GetType().ToString());

        return activity.AddEvent(new ActivityEvent(ExceptionEventName, timestamp, exceptionTags));
    }
}
#endif
