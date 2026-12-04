using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Utility;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging;

/// <summary>
/// Starts a processor for every source that registered handlers. When the host begins stopping, they stop receiving
/// at once, together with the job worker, and then drain while the host stops its other services. The legacy bus keeps
/// receiving through the drain, so draining work still sees other instances' cache invalidations, and stops once the
/// host has stopped.
/// </summary>
internal sealed class MessagingHostedService : IHostedLifecycleService, IDisposable
{
    private readonly MessagingRuntime _runtime;
    private readonly MessagingRegistrations _registrations;
    private readonly IStartupGate? _startupGate;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _stopLock = new();
    private Task _gatedStart = Task.CompletedTask;
    private Task? _stop;
    private Task? _legacyBusStop;
    private bool _hostRaisesLifecycleEvents;

    public MessagingHostedService(MessagingRuntime runtime, MessagingRegistrations registrations, IServiceProvider services)
    {
        _runtime = runtime;
        _registrations = registrations;
        _startupGate = (IStartupGate?)services.GetService(typeof(IStartupGate));
        _logger = runtime.LoggerFactory.CreateLogger<MessagingHostedService>();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Messaging uses {QueueTransport} for queues and {TopicTransport} for topics",
            MessagingInstruments.GetSystemName(_runtime.QueueTransport), MessagingInstruments.GetSystemName(_runtime.TopicTransport));

        LogLeftOutHandlers();
        if (_runtime.Handlers.Count == 0)
            return Task.CompletedTask;

        if (_startupGate is null)
        {
            _runtime.HostState = ProcessingState.Running;
            return StartProcessorsAsync(cancellationToken);
        }

        _gatedStart = Task.Run(StartWhenTheGateOpensAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Stops receiving as soon as the host begins stopping, before any hosted service's <see cref="StopAsync"/>, and starts draining.</summary>
    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _hostRaisesLifecycleEvents, true);
        BeginStop(cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Waits for the drain <see cref="StoppingAsync"/> started, or stops now when the host did not call it. A host that
    /// did not call it won't call <see cref="StoppedAsync"/> either, so the legacy bus stops here after the drain.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await BeginStop(cancellationToken).AnyContext();
        }
        finally
        {
            if (!Volatile.Read(ref _hostRaisesLifecycleEvents))
                await StopLegacyBus(cancellationToken).AnyContext();
        }
    }

    /// <summary>
    /// Stops the legacy bus once every hosted service has stopped, which deletes its instance subscriptions, or they
    /// would keep getting a copy of every publish until they expire.
    /// </summary>
    public Task StoppedAsync(CancellationToken cancellationToken) => StopLegacyBus(cancellationToken);

    /// <summary>Ends a wait for the startup gate when the host is disposed without being stopped.</summary>
    public void Dispose() => _stopping.Cancel();

    private Task BeginStop(CancellationToken cancellationToken)
    {
        lock (_stopLock)
            return _stop ??= StopCoreAsync(cancellationToken);
    }

    private Task StopLegacyBus(CancellationToken cancellationToken)
    {
        lock (_stopLock)
            return _legacyBusStop ??= _runtime.LegacyBus?.StopReceivingAsync(_runtime.Options.ShutdownTimeout, cancellationToken) ?? Task.CompletedTask;
    }

    /// <summary>Stops every processor, even when starting them failed or was interrupted by this shutdown.</summary>
    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        try
        {
            await _gatedStart.AnyContext();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error starting message handlers");
        }

        if (_runtime.HostState != ProcessingState.Faulted)
            _runtime.HostState = ProcessingState.Stopped;

        await _runtime.StopAllAsync(cancellationToken).AnyContext();
    }

    private async Task StartWhenTheGateOpensAsync()
    {
        try
        {
            if (await _startupGate!.WaitAsync(_stopping.Token).AnyContext())
            {
                _runtime.HostState = ProcessingState.Running;
                await StartProcessorsAsync(_stopping.Token).AnyContext();
            }
            else
            {
                _runtime.HostState = ProcessingState.Faulted;
                _logger.LogCritical("Startup failed; message handlers will not run");
            }
        }
        catch (Exception ex) when (_stopping.IsCancellationRequested)
        {
            // Shutdown interrupted the start; StopAsync stops whatever did start.
            if (ex is not OperationCanceledException)
                _logger.LogWarning(ex, "Starting message handlers was interrupted by shutdown");
        }
        catch (Exception ex)
        {
            _runtime.HostState = ProcessingState.Faulted;
            _logger.LogCritical(ex, "Could not start message handlers; they will not run");
        }
    }

    /// <summary>Says which registered handlers <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/> left out, so a process that runs fewer than expected isn't silent.</summary>
    private void LogLeftOutHandlers()
    {
        int registered = _registrations.Handlers.Count;
        if (registered == _runtime.Handlers.Count)
            return;

        if (_runtime.Handlers.Count == 0)
        {
            _logger.LogWarning("RunHandlersWhere left none of the {Registered} registered message handlers to run in this process, so it only sends and publishes. "
                + "If it should handle messages, check the configuration the predicate reads", registered);
            return;
        }

        if (!_logger.IsEnabled(LogLevel.Information))
            return;

        var leftOut = _registrations.Handlers.Except(_runtime.Handlers).Select(h => $"{h.HandlerName} ({_runtime.Types.GetRoute(h.MessageType).Name})");
        _logger.LogInformation("Running {Running} of {Registered} registered message handlers; RunHandlersWhere left out {LeftOut}",
            _runtime.Handlers.Count, registered, String.Join(", ", leftOut));
    }

    private Task StartProcessorsAsync(CancellationToken cancellationToken)
    {
        var sources = _runtime.Handlers.GroupBy(_runtime.GetSource).ToList();
        return Task.WhenAll(sources.Select(source => _runtime.StartProcessorAsync(source.Key, source.ToList(), retryInBackground: true, cancellationToken)));
    }
}
