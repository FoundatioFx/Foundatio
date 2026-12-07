using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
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
    private Task _gatedProvisioning = Task.CompletedTask;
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

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Messaging uses {QueueTransport} for queues and {TopicTransport} for topics",
            MessagingInstruments.GetSystemName(_runtime.QueueTransport), MessagingInstruments.GetSystemName(_runtime.TopicTransport));

        LogLeftOutHandlers();
        if (_startupGate is null)
        {
            await ProvisionSubscriptionsAsync(cancellationToken).AnyContext();
            if (_runtime.Handlers.Count == 0)
                return;

            _runtime.HostState = ProcessingState.Running;
            await StartProcessorsAsync(cancellationToken).AnyContext();
            return;
        }

        // A gated host returns at once, as the processors start after the gate: an unreachable broker must not hold up
        // the other hosted services. Provisioning runs no handlers, so it doesn't wait for the gate.
        _gatedProvisioning = Task.Run(() => ProvisionSubscriptionsAsync(_stopping.Token), CancellationToken.None);
        if (_runtime.Handlers.Count > 0)
            _gatedStart = Task.Run(StartWhenTheGateOpensAsync, CancellationToken.None);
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

        try
        {
            await _gatedProvisioning.AnyContext();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failure that isn't shutdown's is logged and retried by ProvisionSubscriptionsAsync itself.
            _logger.LogWarning(ex, "Creating subscriptions was interrupted by shutdown");
        }
        catch (OperationCanceledException)
        {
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
            _logger.LogInformation("RunHandlersWhere left none of the {Registered} registered message handlers to run in this process, so it only sends and publishes. "
                + "If it should handle messages, check the configuration the predicate reads", registered);
            return;
        }

        if (!_logger.IsEnabled(LogLevel.Information))
            return;

        var leftOut = _registrations.Handlers.Except(_runtime.Handlers).Select(h => $"{h.HandlerName} ({_runtime.Types.GetRoute(h.MessageType).Name})");
        _logger.LogInformation("Running {Running} of {Registered} registered message handlers; RunHandlersWhere left out {LeftOut}",
            _runtime.Handlers.Count, registered, String.Join(", ", leftOut));
    }

    /// <summary>
    /// Creates the subscriptions of <see cref="FoundatioMessagingBuilder.ProvisionSubscription{T}"/> with
    /// <see cref="IMessageTransport.EnsureSubscriptionAsync"/>, before the processors start and without waiting for the startup gate, since they run no handlers;
    /// with a gate, in the background, so start doesn't wait for the broker. One that fails is logged and retried in the
    /// background until it succeeds or the host stops.
    /// </summary>
    private async Task ProvisionSubscriptionsAsync(CancellationToken cancellationToken)
    {
        if (_registrations.ProvisionedSubscriptions.Count == 0)
            return;

        var subscriptions = _registrations.ProvisionedSubscriptions
            .Select(s => MessageSource.Subscription(_runtime.Types.GetRoute(s.Type).Topic, s.Name))
            .Distinct()
            .ToList();
        var created = await Task.WhenAll(subscriptions.Select(s => TryProvisionAsync(s, cancellationToken))).AnyContext();
        foreach (var subscription in subscriptions.Where((_, i) => !created[i]))
            _ = Task.Run(() => RetryProvisionAsync(subscription), CancellationToken.None);
    }

    private async Task<bool> TryProvisionAsync(MessageSource subscription, CancellationToken cancellationToken)
    {
        try
        {
            await _runtime.TopicTransport.EnsureSubscriptionAsync(subscription, cancellationToken).AnyContext();
            _logger.LogDebug("Created subscription {Subscription} of topic {Topic}", subscription.Name, subscription.Topic);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not create subscription {Subscription} of topic {Topic}; retrying in the background. Events published meanwhile don't reach it",
                subscription.Name, subscription.Topic);
            return false;
        }
    }

    private async Task RetryProvisionAsync(MessageSource subscription)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await _runtime.TimeProvider.SafeDelay(delay, _stopping.Token).AnyContext();
                if (_stopping.IsCancellationRequested)
                    return;

                await _runtime.TopicTransport.EnsureSubscriptionAsync(subscription, _stopping.Token).AnyContext();
                _logger.LogInformation("Created subscription {Subscription} of topic {Topic}", subscription.Name, subscription.Topic);
                return;
            }
            catch (Exception ex)
            {
                if (_stopping.IsCancellationRequested)
                    return;

                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromMinutes(1).Ticks));
                _logger.LogError(ex, "Could not create subscription {Subscription} of topic {Topic}; retrying in {Delay}", subscription.Name, subscription.Topic, delay);
            }
        }
    }

    private Task StartProcessorsAsync(CancellationToken cancellationToken)
    {
        var sources = _runtime.Handlers.GroupBy(_runtime.GetSource).ToList();
        return Task.WhenAll(sources.Select(source => _runtime.StartProcessorAsync(source.Key, source.ToList(), retryInBackground: true, cancellationToken)));
    }
}
