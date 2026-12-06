using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Messaging.Transport;
using Foundatio.Serializer;
using Foundatio.Utility;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging.Outbox;

/// <summary>
/// Sends the outbox's committed messages, and creates its committed job enqueues, in every process that registers it. A commit in this process wakes it
/// through <see cref="Signal"/>; otherwise it polls, which also picks up messages other processes committed or left
/// claimed when they crashed. Each message is sent with its own id every time, so a resend after a crash is the same
/// message. It keeps dispatching while message handlers drain at shutdown, since they may commit messages, and stops
/// once every hosted service has stopped.
/// </summary>
internal sealed class OutboxDispatcher : IHostedLifecycleService, IDisposable
{
    private const int MaxErrorLength = 2000;
    // While a backlog lasts, up to this many batches are claimed and sent at once, so the store's and the transport's
    // round trips overlap; messages are not sent in order anyway.
    private const int MaxConcurrentBatches = 4;

    private readonly MessagingRuntime _runtime;
    private readonly OutboxOptions _options;
    private readonly IStartupGate? _startupGate;
    private readonly ILogger _logger;
    private readonly ProcessingStatusTracker _status;
    private readonly IServiceProvider? _services;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _abort = new();
    private Task _loop = Task.CompletedTask;
    private readonly object _helpersLock = new();
    private readonly List<Task> _helpers = [];
    private int _active;
    private bool _hostRaisesLifecycleEvents;

    /// <summary>A dispatcher of <paramref name="store"/>; <paramref name="services"/> resolves the job client that creates staged jobs.</summary>
    public OutboxDispatcher(IOutboxStore store, MessagingRuntime runtime, OutboxOptions options, IStartupGate? startupGate, IServiceProvider? services = null)
    {
        options.Validate();
        Store = store;
        _runtime = runtime;
        _options = options;
        _startupGate = startupGate;
        _services = services;
        _logger = runtime.LoggerFactory.CreateLogger<OutboxDispatcher>();
        _status = new ProcessingStatusTracker(runtime.TimeProvider);
    }

    public IOutboxStore Store { get; }

    /// <summary>Messages claimed and being sent right now.</summary>
    public int Active => Volatile.Read(ref _active);

    public ProcessingStatus GetStatus() => _status.GetStatus("outbox", Active);

    /// <summary>Wakes the dispatcher to claim now, for example after a commit stored messages.</summary>
    public void Signal()
    {
        if (_signal.CurrentCount > 0)
            return;

        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(RunAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _hostRaisesLifecycleEvents, true);
        return Task.CompletedTask;
    }

    /// <summary>Stops here only when the host doesn't raise lifecycle events, so would not call <see cref="StoppedAsync"/>.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
        => Volatile.Read(ref _hostRaisesLifecycleEvents) ? Task.CompletedTask : StopCoreAsync(cancellationToken);

    public Task StoppedAsync(CancellationToken cancellationToken) => StopCoreAsync(cancellationToken);

    public void Dispose()
    {
        _stopping.Cancel();
        _abort.Cancel();
    }

    /// <summary>Lets the batch being sent finish, unless <paramref name="cancellationToken"/> ends the wait first.</summary>
    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        await using var registration = cancellationToken.Register(() => _abort.Cancel()).AnyContext();
        try
        {
            await _loop.AnyContext();
            Task[] helpers;
            lock (_helpersLock)
                helpers = _helpers.ToArray();
            await Task.WhenAll(helpers).AnyContext();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The outbox dispatcher stopped with an error");
        }
    }

    private async Task RunAsync()
    {
        var stoppingToken = _stopping.Token;
        try
        {
            if (_startupGate is not null && !await _startupGate.WaitAsync(stoppingToken).AnyContext())
            {
                _status.MarkFaulted(new InvalidOperationException("Startup failed; the outbox will not dispatch"));
                _logger.LogCritical("Startup failed; the outbox will not dispatch, so messages sent through it wait until another process sends them");
                return;
            }

            _status.MarkRunning();
            int failures = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                int claimed;
                try
                {
                    claimed = await DispatchBatchAsync(stoppingToken).AnyContext();
                    _status.RecordSuccess();
                    failures = 0;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    failures++;
                    var delay = GetRetryDelay(failures);
                    _status.RecordFailure(ex, "Dispatching");
                    _logger.LogError(ex, "Could not dispatch outbox messages; trying again in {Delay}", delay);
                    await Task.Delay(delay, stoppingToken).AnyContext();
                    continue;
                }

                if (claimed < _options.BatchSize)
                    await WaitForSignalAsync(stoppingToken).AnyContext();
                else
                    StartHelpers(stoppingToken);
            }
        }
        catch (Exception ex) when (stoppingToken.IsCancellationRequested)
        {
            if (ex is not OperationCanceledException)
                _logger.LogWarning(ex, "Shutdown interrupted dispatching outbox messages; the ones claimed are sent again when their claim ends");
        }
        catch (Exception ex)
        {
            _status.MarkFaulted(ex);
            _logger.LogCritical(ex, "The outbox dispatcher failed and stopped");
            return;
        }

        _status.MarkStopped();
    }

    /// <summary>
    /// A full batch means a backlog: starts dispatch loops alongside this one, up to <see cref="MaxConcurrentBatches"/> in
    /// all, each of which stops at its first batch that isn't full, so only one loop ever polls.
    /// </summary>
    private void StartHelpers(CancellationToken stoppingToken)
    {
        lock (_helpersLock)
        {
            _helpers.RemoveAll(h => h.IsCompleted);
            while (_helpers.Count < MaxConcurrentBatches - 1 && !stoppingToken.IsCancellationRequested)
                _helpers.Add(Task.Run(() => DispatchBacklogAsync(stoppingToken), CancellationToken.None));
        }
    }

    private async Task DispatchBacklogAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested && await DispatchBatchAsync(stoppingToken).AnyContext() >= _options.BatchSize)
            {
            }
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // The main loop records the failure and backs off when it meets it too.
            _logger.LogDebug(ex, "A helper dispatching the outbox's backlog stopped");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Shutdown interrupted dispatching outbox messages; the ones claimed are sent again when their claim ends");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task WaitForSignalAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _signal.WaitAsync(_options.PollInterval, stoppingToken).AnyContext();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Claims one batch and settles each message, returning how many were claimed.</summary>
    internal async Task<int> DispatchBatchAsync(CancellationToken stoppingToken)
    {
        var messages = await Store.ClaimAsync(_options.BatchSize, _options.LeaseDuration, stoppingToken).AnyContext();
        if (messages.Count == 0)
            return 0;

        Interlocked.Add(ref _active, messages.Count);
        try
        {
            var sendToken = _abort.Token;
            var now = _runtime.TimeProvider.GetUtcNow();
            var completed = new List<string>(messages.Count);
            foreach (var group in messages.GroupBy(m => m.Destination, StringComparer.Ordinal))
            {
                if (JobClient.IsStagedJob(group.Key))
                {
                    foreach (var job in group)
                        await CreateJobAsync(job, completed, sendToken).AnyContext();

                    continue;
                }

                MessageDestination destination;
                try
                {
                    destination = ParseDestination(group.Key);
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException)
                {
                    foreach (var message in group)
                        await FailAsync(message, ex).AnyContext();

                    continue;
                }

                var due = new List<StagedMessage>(messages.Count);
                foreach (var message in group)
                {
                    if (message.ExpiresAt is { } expiresAt && expiresAt <= now)
                    {
                        _logger.LogWarning("Dropped outbox message {MessageId} ({MessageType}) for {Destination}: its time to live ended at {ExpiresAt} before it was sent",
                            message.Id, message.MessageType, message.Destination, expiresAt);
                        completed.Add(message.Id);
                    }
                    else
                    {
                        due.Add(message);
                    }
                }

                if (due.Count > 0)
                    await SendAsync(destination, due, completed, sendToken).AnyContext();
            }

            if (completed.Count > 0)
                await Store.CompleteAsync(completed, sendToken).AnyContext();
        }
        finally
        {
            Interlocked.Add(ref _active, -messages.Count);
        }

        return messages.Count;
    }

    /// <summary>Creates a staged job in the job store; a job that already exists, from an earlier dispatch, is not created again.</summary>
    private async Task CreateJobAsync(StagedMessage job, List<string> completed, CancellationToken cancellationToken)
    {
        try
        {
            var client = _services?.GetService(typeof(JobClient)) as JobClient
                ?? throw new InvalidOperationException("This process has no job store (AddFoundatioJobs), so it can't create the job; a process that has one will.");

            await client.CreateStagedAsync(job, cancellationToken).AnyContext();
            completed.Add(job.Id);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            await FailAsync(job, ex).AnyContext();
        }
    }

    private async Task SendAsync(MessageDestination destination, List<StagedMessage> messages, List<string> completed, CancellationToken cancellationToken)
    {
        var transport = _runtime.GetTransport(destination.Kind);
        int batchSize = Math.Max(1, transport.Capabilities.MaxSendBatchSize);
        for (int start = 0; start < messages.Count; start += batchSize)
        {
            var chunk = messages.GetRange(start, Math.Min(batchSize, messages.Count - start));
            try
            {
                await SendChunkAsync(transport, destination, chunk, cancellationToken).AnyContext();
                completed.AddRange(chunk.Select(m => m.Id));
            }
            catch (Exception ex) when (IsPermanent(ex) && chunk.Count > 1)
            {
                // Send one at a time, so only the message that can never be sent is parked.
                foreach (var message in chunk)
                    await SendAsync(destination, [message], completed, cancellationToken).AnyContext();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                foreach (var message in chunk)
                    await FailAsync(message, ex).AnyContext();
            }
        }
    }

    private async Task SendChunkAsync(IMessageTransport transport, MessageDestination destination, List<StagedMessage> chunk, CancellationToken cancellationToken)
    {
        string operation = destination.Kind == MessageDestinationKind.Topic ? "publish" : "send";
        string system = MessagingInstruments.GetSystemName(transport);
        var outgoing = chunk.Select(m => new OutgoingMessage
        {
            MessageId = m.Id,
            Body = m.Body,
            Headers = m.Headers,
            DeliverAt = m.DeliverAt,
            GroupKey = m.GroupKey,
            DeduplicationId = m.DeduplicationId
        }).ToList();

        using var activity = StartActivity(system, operation, destination, chunk);
        try
        {
            await transport.SendAsync(destination, outgoing, cancellationToken).AnyContext();
        }
        catch (Exception ex)
        {
            string errorType = ex.GetType().FullName ?? ex.GetType().Name;
            if (activity is not null)
            {
                activity.SetTag(MessagingInstruments.ErrorType, errorType);
                activity.SetErrorStatus(ex);
            }

            MessageClient.RecordSent(system, operation, destination.Name, outgoing.Count, errorType);
            throw;
        }

        MessageClient.RecordSent(system, operation, destination.Name, outgoing.Count, null);
        if (_runtime.Observer is { } observer)
        {
            foreach (var message in outgoing)
            {
                if (_runtime.Types.TryGetType(message.Headers, out var type) && _runtime.Serializer.Deserialize(message.Body, type) is { } payload)
                    observer.OnSent(destination, payload, message);
            }
        }
    }

    /// <summary>
    /// A producer span for the dispatch, a child of the span the message was staged in, so a trace shows the request,
    /// the dispatch and the handling together.
    /// </summary>
    private static Activity? StartActivity(string system, string operation, MessageDestination destination, List<StagedMessage> chunk)
    {
        var source = FoundatioDiagnostics.ActivitySource;
        if (!source.HasListeners())
            return null;

        var first = chunk[0];
        ActivityContext.TryParse(first.Headers.GetValueOrDefault(KnownHeaders.TraceParent), first.Headers.GetValueOrDefault(KnownHeaders.TraceState), out var parent);
        var activity = source.StartActivity(String.Concat(operation, " ", destination.Name), ActivityKind.Producer, parent);
        if (activity is not { IsAllDataRequested: true })
            return activity;

        activity.SetTag(MessagingInstruments.System, system);
        activity.SetTag(MessagingInstruments.OperationType, "send");
        activity.SetTag(MessagingInstruments.OperationName, operation);
        activity.SetTag(MessagingInstruments.DestinationName, destination.Name);
        if (chunk.Count == 1)
        {
            activity.SetTag(MessagingInstruments.MessageId, first.Id);
            activity.SetTag(MessagingInstruments.MessageType, first.MessageType);
        }
        else
        {
            activity.SetTag(MessagingInstruments.BatchMessageCount, chunk.Count);
        }

        return activity;
    }

    /// <summary>Parks a message that can never be sent, or retries it after a backoff. A store error leaves it to be claimed again when its lease ends.</summary>
    private async Task FailAsync(StagedMessage message, Exception exception)
    {
        string error = $"{exception.GetType().Name}: {exception.Message}";
        if (error.Length > MaxErrorLength)
            error = error[..MaxErrorLength];

        try
        {
            if (IsPermanent(exception))
            {
                await Store.ParkAsync(message.Id, error, _abort.Token).AnyContext();
                _logger.LogError(exception, "Parked outbox message {MessageId} ({MessageType}) for {Destination}: it can never be sent. It stays in the outbox until it is deleted or released",
                    message.Id, message.MessageType, message.Destination);
                return;
            }

            var delay = GetRetryDelay(message.Attempts);
            await Store.RetryAsync(message.Id, delay, error, _abort.Token).AnyContext();
            _logger.LogWarning(exception, "Could not send outbox message {MessageId} ({MessageType}) to {Destination} on attempt {Attempt}; trying again in {Delay}",
                message.Id, message.MessageType, message.Destination, message.Attempts, delay);
        }
        catch (Exception ex) when (!_abort.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not record the failed send of outbox message {MessageId}; it is sent again when its claim ends", message.Id);
        }
    }

    /// <summary>Doubles from 1 second per attempt, up to <see cref="OutboxOptions.MaxRetryDelay"/>, with up to 10% jitter.</summary>
    private TimeSpan GetRetryDelay(int attempt)
    {
        double seconds = Math.Min(_options.MaxRetryDelay.TotalSeconds, Math.Pow(2, Math.Clamp(attempt - 1, 0, 30)));
        return TimeSpan.FromSeconds(seconds * (1 + Random.Shared.NextDouble() * 0.1));
    }

    /// <summary>Parses the <see cref="StagedMessage.Destination"/> of a message: <c>queue:name</c> or <c>topic:name</c>.</summary>
    /// <exception cref="FormatException">It is neither.</exception>
    internal static MessageDestination ParseDestination(string value)
    {
        int separator = value.IndexOf(':');
        string kind = separator > 0 ? value[..separator] : String.Empty;
        string name = value[(separator + 1)..];
        return kind switch
        {
            "queue" => MessageDestination.Queue(name),
            "topic" => MessageDestination.Topic(name),
            _ => throw new FormatException($"Outbox destination \"{value}\" is not queue:name, topic:name or job:name.")
        };
    }

    /// <summary>Errors that sending the same message again would repeat, so the message is parked instead of retried.</summary>
    private static bool IsPermanent(Exception exception)
        => exception is MessageTooLargeException or ArgumentException or NotSupportedException or FormatException;
}
