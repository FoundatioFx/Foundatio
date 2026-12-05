using System;
using System.Collections.Generic;
using System.Linq;
using Foundatio.Messaging.Outbox;
using Foundatio.Utility;

namespace Foundatio.Messaging;

/// <summary>
/// What this process's message handlers are doing, one entry per source they receive from. Registered by
/// <c>AddFoundatioMessaging</c>; Foundatio.Extensions.Hosting turns it into a health check.
/// </summary>
public sealed class MessagingStatus
{
    private readonly MessagingRuntime _runtime;
    private readonly OutboxDispatcher? _outbox;
    private readonly Lazy<IReadOnlyList<MessageSource>> _registeredSources;

    internal MessagingStatus(MessagingRuntime runtime, OutboxDispatcher? outbox = null)
    {
        _runtime = runtime;
        _outbox = outbox;
        _registeredSources = new Lazy<IReadOnlyList<MessageSource>>(() => runtime.Handlers.Select(runtime.GetSource).Distinct().ToList());
    }

    /// <summary>
    /// The sources of the handlers this process runs, plus runtime subscriptions, and <c>outbox</c> for the dispatcher of
    /// <see cref="FoundatioMessagingBuilder.UseOutbox"/>, whose <see cref="ProcessingStatus.Active"/> is the messages it
    /// is sending. Empty when this process only sends without an outbox. Sources are
    /// <see cref="ProcessingState.Starting"/> until the startup gate opens and their receiver connects.
    /// </summary>
    public IReadOnlyList<ProcessingStatus> GetProcessors()
    {
        var processors = _runtime.GetProcessors();
        var result = processors.Select(p => p.GetStatus()).ToList();
        if (_outbox is not null)
            result.Add(_outbox.GetStatus());

        var hostState = _runtime.HostState;
        foreach (var source in _registeredSources.Value)
        {
            if (processors.Any(p => p.Source == source))
                continue;

            result.Add(new ProcessingStatus
            {
                Name = source.ToString(),
                State = hostState == ProcessingState.Running ? ProcessingState.Starting : hostState,
                LastError = hostState == ProcessingState.Faulted ? "Startup failed; message handlers will not run" : null
            });
        }

        return result;
    }

    /// <summary>
    /// <c>sends</c>, while this process's sends and publishes through <see cref="IMessageClient"/> are failing: from
    /// the first that throws until the next that succeeds, with its <see cref="ProcessingStatus.FailingSince"/> and
    /// <see cref="ProcessingStatus.LastError"/>. Null while they succeed, or before any. It lets a process that only
    /// sends, which has no processors, report a broker it can't reach; the health check reports it as Degraded.
    /// </summary>
    public ProcessingStatus? GetSendStatus() => _runtime.Sends.GetStatus();
}
