using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;

namespace Foundatio.Tests.Utility;

/// <summary>
/// Records the SQL Server commands a filter selects, through the diagnostic events SqlClient
/// raises for every command, which is what OpenTelemetry's SqlClient instrumentation turns into spans. Each recorded
/// command notes whether <see cref="FoundatioDiagnostics.IsBackgroundCommand"/> recognises it.
/// </summary>
internal sealed class SqlClientCommandRecorder : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly Func<DbCommand, bool> _include;
    private readonly ConcurrentQueue<RecordedCommand> _commands = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly IDisposable _listeners;
    private volatile bool _recording;

    public SqlClientCommandRecorder(Func<DbCommand, bool> include)
    {
        _include = include;
        _listeners = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public IReadOnlyList<RecordedCommand> Commands => _commands.ToArray();

    /// <summary>Starts recording, after what a test doesn't want to record, such as creating the tables.</summary>
    public void Start() => _recording = true;

    public void Dispose()
    {
        _recording = false;
        _listeners.Dispose();
        lock (_subscriptions)
        {
            foreach (var subscription in _subscriptions)
                subscription.Dispose();
        }
    }

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name != "SqlClientDiagnosticListener")
            return;

        lock (_subscriptions)
            _subscriptions.Add(listener.Subscribe(this));
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> value)
    {
        if (!_recording || !value.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal))
            return;

        if (value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is DbCommand command && _include(command))
            _commands.Enqueue(new RecordedCommand(command.CommandText, FoundatioDiagnostics.IsBackgroundCommand(command)));
    }

    void IObserver<DiagnosticListener>.OnCompleted()
    {
    }

    void IObserver<DiagnosticListener>.OnError(Exception error)
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnCompleted()
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error)
    {
    }

    public override string ToString() => String.Join(Environment.NewLine + "---" + Environment.NewLine, Commands.Select(c => c.Text));
}

internal sealed record RecordedCommand(string Text, bool IsBackground);
