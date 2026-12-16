using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Resilience;
using Foundatio.Serializer;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Messaging;

public abstract class MessageBusBase<TOptions> : IMessageBus, IHaveLogger, IHaveLoggerFactory, IHaveTimeProvider, IHaveResiliencePolicyProvider, IMessagingDiagnostics, IDisposable, IAsyncDisposable where TOptions : SharedMessageBusOptions
{
    protected readonly ConcurrentDictionary<string, Subscriber> _subscribers = new();
    protected readonly TOptions _options;
    protected readonly ILogger _logger;
    protected readonly ILoggerFactory _loggerFactory;
    protected readonly TimeProvider _timeProvider;
    protected readonly IResiliencePolicyProvider _resiliencePolicyProvider;
    protected readonly IResiliencePolicy _resiliencePolicy;
    protected readonly ISerializer _serializer;
    private readonly CancellationTokenSource _disposedCancellationTokenSource = new();
    private int _disposeState;
    protected bool IsDisposed => Volatile.Read(ref _disposeState) != 0;

    /// <summary>
    /// Signals that this instance is being disposed by setting <see cref="IsDisposed"/>.
    /// Unlike <see cref="MaintenanceBase.SignalDispose"/>, does not cancel the token immediately
    /// because <see cref="MessageBusBase{TOptions}"/> cancels after shutdown completes.
    /// </summary>
    /// <returns><c>true</c> if this is the first caller; <c>false</c> if already signaled.</returns>
    protected bool SignalDispose()
    {
        return Interlocked.CompareExchange(ref _disposeState, 1, 0) == 0;
    }

    public MessageBusBase(TOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger(GetType());
        _timeProvider = options.TimeProvider ?? TimeProvider.System;

        _resiliencePolicyProvider = options.ResiliencePolicyProvider;
        _resiliencePolicy = _resiliencePolicyProvider.GetPolicy<MessageBusBase<TOptions>, IMessageBus>(
            builder => builder.WithUnhandledException<MessageBusException>(),
            _logger, _timeProvider);

        _serializer = options.Serializer ?? DefaultSerializer.Instance;
        MessageBusId = _options.Topic + Guid.NewGuid().ToString("N").Substring(10);
    }

    /// <summary>
    /// Gets a cancellation token that is canceled when this instance is disposed.
    /// Use this token to cancel background operations during shutdown.
    /// </summary>
    protected CancellationToken DisposedCancellationToken => _disposedCancellationTokenSource.Token;

    /// <summary>
    /// Creates a linked cancellation token source that combines the provided token with the disposal token.
    /// This allows operations to be cancelled by either the caller or when this instance is disposed.
    /// </summary>
    /// <param name="cancellationToken">The caller's cancellation token to link.</param>
    /// <returns>A new <see cref="CancellationTokenSource"/> that should be disposed by the caller.</returns>
    protected CancellationTokenSource GetLinkedDisposableCancellationTokenSource(CancellationToken cancellationToken)
    {
        return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, DisposedCancellationToken);
    }

    ILogger IHaveLogger.Logger => _logger;
    ILoggerFactory IHaveLoggerFactory.LoggerFactory => _loggerFactory;
    TimeProvider IHaveTimeProvider.TimeProvider => _timeProvider;
    IResiliencePolicyProvider IHaveResiliencePolicyProvider.ResiliencePolicyProvider => _resiliencePolicyProvider;
    string IMessagingDiagnostics.MessagingSystem => MessagingSystem;
    string IMessagingDiagnostics.DestinationName => _options.Topic;

    /// <summary>
    /// The value of the <c>messaging.system.name</c> tag on publish and handle activities.
    /// </summary>
    protected virtual string MessagingSystem => "foundatio";

    /// <summary>
    /// Called before publishing to ensure the topic exists. The <paramref name="cancellationToken"/>
    /// is always <see cref="MaintenanceBase.DisposedCancellationToken"/>; topic creation should only
    /// abort when the message bus is being disposed, never due to an individual caller's cancellation.
    /// </summary>
    protected virtual Task EnsureTopicCreatedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected abstract Task PublishImplAsync(string messageType, object message, MessageOptions options, CancellationToken cancellationToken);

    public async Task PublishAsync(Type messageType, object message, MessageOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed)
            throw new MessageBusException($"Cannot publish: message bus has been disposed (MessageBusId: {MessageBusId}).");

        options = options is null
            ? new MessageOptions()
            : options with { Properties = PropertyDictionary.Copy(options.Properties) };

        using var activity = StartPublishActivity(messageType, options);

        if (String.IsNullOrEmpty(options.CorrelationId))
            options.CorrelationId = TraceContext.GetCorrelationId(Activity.Current);

        TraceContext.Inject(Activity.Current, options.Properties);
        EnrichPublishActivity(activity, messageType, options);

        try
        {
            // Use DisposedCancellationToken for setup: topic creation should only abort on disposal,
            // not due to an individual caller's cancellation token.
            await EnsureTopicCreatedAsync(DisposedCancellationToken).AnyContext();

            using var linkedCancellationTokenSource = GetLinkedDisposableCancellationTokenSource(cancellationToken);
            await PublishImplAsync(GetMappedMessageType(messageType), message, options, linkedCancellationTokenSource.Token).AnyContext();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not MessageBusException)
        {
            activity?.SetErrorStatus(ex);
            throw new MessageBusException($"Error publishing {messageType.Name}: {ex.Message}", ex);
        }
        catch (MessageBusException ex)
        {
            activity?.SetErrorStatus(ex);
            throw;
        }
    }

    protected virtual Activity? StartPublishActivity(Type messageType, MessageOptions options)
    {
        var activity = FoundatioDiagnostics.ActivitySource.StartActivity("Publish", ActivityKind.Producer);
        if (activity is null)
            return null;

        activity.DisplayName = $"Publish: {messageType.Name}";
        return activity;
    }

    protected virtual void EnrichPublishActivity(Activity? activity, Type messageType, MessageOptions options)
    {
        if (activity is null || !activity.IsAllDataRequested)
            return;

        activity.AddTag("MessageType", GetMappedMessageType(messageType));
        TraceContext.Enrich(activity, MessagingSystem, "send", "publish", _options.Topic, options.UniqueId, options.CorrelationId);
    }

    private readonly ConcurrentDictionary<Type, string> _mappedMessageTypesCache = new();
    protected string GetMappedMessageType(Type messageType)
    {
        return _mappedMessageTypesCache.GetOrAdd(messageType, type =>
        {
            var reversedMap = _options.MessageTypeMappings.ToDictionary(kvp => kvp.Value, kvp => kvp.Key);
            if (reversedMap.ContainsKey(type))
                return reversedMap[type];

            return String.Concat(messageType.FullName, ", ", messageType.Assembly.GetName().Name);
        });
    }

    private readonly ConcurrentDictionary<string, Type> _knownMessageTypesCache = new();
    protected virtual Type? GetMappedMessageType(string? messageType)
    {
        if (String.IsNullOrEmpty(messageType))
            return null;

        if (_knownMessageTypesCache.TryGetValue(messageType, out var cachedType))
            return cachedType;

        Type? resolvedType = null;

        if (_options.MessageTypeMappings.TryGetValue(messageType, out Type? typeMapping))
        {
            if (typeMapping is not null)
                resolvedType = typeMapping;
            else
                _logger.LogWarning("Message type mapping for {MessageType} resolved to null; falling back to Type.GetType", messageType);
        }

        if (resolvedType is null)
        {
            try
            {
                resolvedType = Type.GetType(messageType);
            }
            catch (Exception)
            {
                try
                {
                    // try resolve type without version
                    string[] typeParts = messageType.Split(',');
                    string shortType = typeParts.Length >= 2
                        ? String.Join(",", typeParts[0], typeParts[1])
                        : messageType;

                    resolvedType = Type.GetType(shortType);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error getting message body type: {MessageType}", messageType);
                }
            }
        }

        if (resolvedType is not null)
            _knownMessageTypesCache.TryAdd(messageType, resolvedType);

        return resolvedType;
    }

    /// <summary>
    /// Called during the first phase of disposal, <b>before</b> <see cref="DisposedCancellationToken"/>
    /// is cancelled and <b>before</b> subscribers are cleared.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Override this method to gracefully drain in-flight work (stop processors, close consumer
    /// groups, flush buffers). Subscribers are still registered and the cancellation token is
    /// still active, so handlers can finish processing normally.
    /// </para>
    /// <para>
    /// The base implementation delegates to <see cref="RemoveTopicSubscriptionAsync"/> so that
    /// existing provider overrides continue to work without changes.
    /// </para>
    /// </remarks>
    protected virtual Task ShutdownAsync() => RemoveTopicSubscriptionAsync();

    /// <summary>
    /// Called during the second phase of disposal, <b>after</b> <see cref="DisposedCancellationToken"/>
    /// is cancelled and <b>after</b> subscribers are cleared.
    /// </summary>
    /// <remarks>
    /// Override this method to tear down transport infrastructure — close connections,
    /// dispose clients, await background listener tasks. No subscribers remain at this point
    /// and the cancellation token has been signaled, so background loops should have exited.
    /// </remarks>
    protected virtual Task CleanupAsync() => Task.CompletedTask;

    /// <summary>
    /// Called during the first phase of disposal to remove transport-level topic subscriptions.
    /// New providers should prefer overriding <see cref="ShutdownAsync"/> instead, which calls
    /// this method by default.
    /// </summary>
    protected virtual Task RemoveTopicSubscriptionAsync() => Task.CompletedTask;

    /// <summary>
    /// Called after subscribing to ensure the topic subscription infrastructure exists. The
    /// <paramref name="cancellationToken"/> is always <see cref="MaintenanceBase.DisposedCancellationToken"/>;
    /// subscription setup should only abort when the message bus is being disposed, never due to
    /// an individual caller's cancellation.
    /// </summary>
    protected virtual Task EnsureTopicSubscriptionAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected virtual Task SubscribeImplAsync<T>(Func<T, CancellationToken, Task> handler, CancellationToken cancellationToken) where T : class
    {
        var subscriber = new Subscriber
        {
            CancellationToken = cancellationToken,
            Type = typeof(T),
            Action = (message, token) =>
            {
                if (message is T typedMessage)
                    return handler(typedMessage, token);

                if (message is null)
                {
                    _logger.LogWarning("Subscriber action skipped: message body is null (likely a deserialization failure) for subscriber type {SubscriberType}", typeof(T));
                    return Task.CompletedTask;
                }

                _logger.LogTrace("Unable to call subscriber action: {MessageType} cannot be safely casted to {SubscriberType}", message.GetType(), typeof(T));
                return Task.CompletedTask;
            }
        };

        if (cancellationToken != CancellationToken.None)
        {
            // CancellationToken.Register only accepts synchronous callbacks, so we cannot safely
            // call RemoveTopicSubscriptionAsync here. The async-capable CancelAsync was added in
            // .NET 8 but still does not support async callbacks — see:
            // https://github.com/dotnet/runtime/issues/31315
            // Topic subscription teardown is handled during DisposeAsync via ShutdownAsync/CleanupAsync.
            cancellationToken.Register(() =>
            {
                _subscribers.TryRemove(subscriber.Id, out _);
            });
        }

        if (subscriber.Type.Name == "IMessage`1" && subscriber.Type.GenericTypeArguments.Length == 1)
        {
            var modelType = subscriber.Type.GenericTypeArguments.Single();
            subscriber.GenericType = typeof(Message<>).MakeGenericType(modelType);
        }

        if (!_subscribers.TryAdd(subscriber.Id, subscriber))
            _logger.LogError("Unable to add subscriber {SubscriberId}", subscriber.Id);

        return Task.CompletedTask;
    }

    public async Task SubscribeAsync<T>(Func<T, CancellationToken, Task> handler, CancellationToken cancellationToken = default) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed)
            throw new MessageBusException($"Cannot subscribe: message bus has been disposed (MessageBusId: {MessageBusId}).");
        _logger.LogTrace("Adding subscriber for {MessageType}", typeof(T).FullName);

        await SubscribeImplAsync(handler, cancellationToken).AnyContext();
        // Use DisposedCancellationToken for setup: subscription infrastructure should only abort on disposal,
        // not due to the caller's cancellation token.
        await EnsureTopicSubscriptionAsync(DisposedCancellationToken).AnyContext();
    }

    protected List<Subscriber> GetMessageSubscribers(IMessage message)
    {
        return _subscribers.Values.Where(s => SubscriberHandlesMessage(s, message)).ToList();
    }

    protected virtual bool SubscriberHandlesMessage(Subscriber subscriber, IMessage message)
    {
        if (subscriber.Type == typeof(IMessage))
            return true;

        var clrType = message.ClrType ?? GetMappedMessageType(message.Type);
        if (clrType is null)
        {
            _logger.LogWarning("Unable to resolve CLR type for message body type: ClrType={MessageClrType} Type={MessageType}", message.ClrType, message.Type);
            return false;
        }

        if (subscriber.IsAssignableFrom(clrType))
            return true;

        return false;
    }

    protected virtual byte[] SerializeMessageBody(string messageType, object body)
    {
        if (body is null)
            return [];

        return _serializer.SerializeToBytes(body);
    }

    protected virtual object? DeserializeMessageBody(IMessage message)
    {
        if (message.Data.IsEmpty)
            return null;

        object? body;
        try
        {
            var clrType = message.ClrType ?? GetMappedMessageType(message.Type);
            body = clrType != null ? _serializer.Deserialize(message.Data, clrType) : GetRawBody(message.Data);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deserializing message body: {Message}", ex.Message);
            return null;
        }

        return body;
    }

    /// <summary>
    /// Returns the raw payload as a <see cref="byte"/> array for subscribers that consume the body
    /// without a mapped CLR type (e.g. <c>Subscribe&lt;byte[]&gt;()</c>).
    /// </summary>
    /// <remarks>
    /// When the payload already wraps a full-length managed array (offset 0, count equal to the array
    /// length) the underlying array is returned directly, preserving the no-copy behavior that existed
    /// before <see cref="IMessage.Data"/> became a <see cref="ReadOnlyMemory{T}"/>. Otherwise the memory
    /// is copied to honor the <c>byte[]</c> contract.
    /// </remarks>
    private static byte[] GetRawBody(ReadOnlyMemory<byte> data)
    {
        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Array is not null
            && segment.Offset == 0 && segment.Count == segment.Array.Length)
        {
            return segment.Array;
        }

        return data.ToArray();
    }

    protected async Task SendMessageToSubscribersAsync(IMessage message)
    {
        if (IsDisposed)
        {
            _logger.LogTrace("Message bus {MessageBusId} is disposed, skipping message delivery for type {MessageType}", MessageBusId, message.Type);
            return;
        }

        var subscribers = GetMessageSubscribers(message);

        _logger.LogTrace("Found {SubscriberCount} subscribers for message type: ClrType={MessageClrType} Type={MessageType}", subscribers.Count, message.ClrType, message.Type);

        if (subscribers.Count == 0)
            return;

        var subscriberHandlers = subscribers.Select(subscriber =>
        {
            if (subscriber.CancellationToken.IsCancellationRequested)
            {
                if (_subscribers.TryRemove(subscriber.Id, out _))
                {
                    _logger.LogTrace("Removed cancelled subscriber: {SubscriberId}", subscriber.Id);
                }
                else
                {
                    _logger.LogTrace("Unable to remove cancelled subscriber: {SubscriberId}", subscriber.Id);
                }

                return Task.CompletedTask;
            }

            return Task.Run(async () =>
            {
                if (DisposedCancellationToken.IsCancellationRequested || subscriber.CancellationToken.IsCancellationRequested)
                {
                    _logger.LogTrace("The cancelled subscriber action will not be called: {SubscriberId}", subscriber.Id);
                    return;
                }

                _logger.LogTrace("Calling subscriber action: {SubscriberId}", subscriber.Id);
                using var activity = StartHandleMessageActivity(message);

                try
                {
                    using (_logger.BeginScope(s => s
                               .PropertyIf("UniqueId", message.UniqueId, !String.IsNullOrEmpty(message.UniqueId))
                               .PropertyIf("CorrelationId", message.CorrelationId, !String.IsNullOrEmpty(message.CorrelationId))))
                    {
                        if (subscriber.Type == typeof(IMessage))
                        {
                            await subscriber.Action(message, subscriber.CancellationToken).AnyContext();
                        }
                        else if (subscriber.GenericType is not null)
                        {
                            object? typedMessage = Activator.CreateInstance(subscriber.GenericType, message);
                            if (typedMessage is null)
                            {
                                _logger.LogError("Skipping subscriber {SubscriberId}: failed to create typed message wrapper for type {MessageType}", subscriber.Id, message.Type);
                                return;
                            }

                            await subscriber.Action(typedMessage, subscriber.CancellationToken).AnyContext();
                        }
                        else
                        {
                            object? body = message.GetBody();
                            if (body is null)
                            {
                                _logger.LogWarning("Skipping subscriber {SubscriberId}: message body deserialization returned null for type {MessageType}", subscriber.Id, message.Type);
                                return;
                            }

                            await subscriber.Action(body, subscriber.CancellationToken).AnyContext();
                        }
                    }

                    _logger.LogTrace("Finished calling subscriber action: {SubscriberId}", subscriber.Id);
                }
                catch (Exception ex)
                {
                    activity?.SetErrorStatus(ex);
                    throw;
                }
            }, DisposedCancellationToken);
        });

        try
        {
            await Task.WhenAll(subscriberHandlers.ToArray());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending message to subscribers: {Message}", ex.Message);
            throw new MessageBusException($"Error sending message to subscribers: {ex.Message}", ex);
        }

        _logger.LogTrace("Done enqueueing message to {SubscriberCount} subscribers for message type {MessageType}", subscribers.Count, message.Type);
    }

    protected virtual Activity? StartHandleMessageActivity(IMessage message)
    {
        var activity = TraceContext.StartConsumerActivity("HandleMessage", _options.TraceContextMode, message.Properties, message.CorrelationId, _logger, message.UniqueId);
        if (activity is null)
            return null;

        activity.DisplayName = $"Message: {message.ClrType?.Name ?? message.Type}";

        EnrichHandleMessageActivity(activity, message);
        return activity;
    }

    protected virtual void EnrichHandleMessageActivity(Activity activity, IMessage message)
    {
        if (!activity.IsAllDataRequested)
            return;

        activity.AddTag("MessageType", message.Type);
        activity.AddTag("ClrType", message.ClrType?.FullName);
        activity.AddTag("UniqueId", message.UniqueId);
        activity.AddTag("CorrelationId", message.CorrelationId);
        TraceContext.Enrich(activity, MessagingSystem, "process", "process", _options.Topic, message.UniqueId, message.CorrelationId);

        if (message.Properties is not { Count: > 0 })
            return;

        foreach (var p in message.Properties)
        {
            if (!TraceContext.IsTraceContextKey(p.Key))
                activity.AddTag(p.Key, p.Value);
        }
    }

    /// <summary>
    /// Schedules a message for delayed delivery using an in-memory timer.
    /// </summary>
    /// <remarks>
    /// This method calls <see cref="PublishAsync"/> (not <see cref="PublishImplAsync"/>) to ensure
    /// topic infrastructure is re-established if needed (e.g., after reconnection for external providers).
    /// The <see cref="MessageOptions.DeliveryDelay"/> is cleared via record copy to prevent infinite recursion.
    /// The Properties dictionary is cloned to avoid shared mutable state between the caller and delayed delivery.
    /// </remarks>
    protected void SendDelayedMessage(Type messageType, object message, MessageOptions options)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);

        var delay = options.DeliveryDelay.GetValueOrDefault();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(delay, TimeSpan.Zero);

        // Clone options to capture current state and avoid shared mutable state
        var clonedOptions = options with
        {
            DeliveryDelay = null, // Clear to prevent infinite recursion
            Properties = new Dictionary<string, string>(options.Properties)
        };

        var sendTime = _timeProvider.GetUtcNow().UtcDateTime.SafeAdd(delay);
        Task.Factory.StartNew(async () =>
        {
            await _timeProvider.SafeDelay(delay, _disposedCancellationTokenSource.Token).AnyContext();
            if (_disposedCancellationTokenSource.IsCancellationRequested)
            {
                _logger.LogTrace("Discarding delayed message scheduled for {SendTime:O} for type {MessageType}", sendTime, messageType);
                return;
            }

            _logger.LogTrace("Sending delayed message scheduled for {SendTime:O} for type {MessageType}", sendTime, messageType);

            try
            {
                await _resiliencePolicy.ExecuteAsync(async ct =>
                {
                    await PublishAsync(messageType, message, clonedOptions, ct).AnyContext();
                }, _disposedCancellationTokenSource.Token).AnyContext();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish delayed message for type {MessageType}: {Message}", messageType, ex.Message);
            }
        }, _disposedCancellationTokenSource.Token);
    }

    public string MessageBusId { get; init; }

    public virtual async ValueTask DisposeAsync()
    {
        if (!SignalDispose())
        {
            _logger.LogTrace("MessageBus {MessageBusId} async dispose was already called", MessageBusId);
            return;
        }

        _logger.LogTrace("MessageBus {MessageBusId} async dispose", MessageBusId);

        try
        {
            await ShutdownAsync().AnyContext();
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogTrace(ex, "Shutdown cancelled for {MessageBusId}", MessageBusId);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Resource already disposed during shutdown for {MessageBusId}", MessageBusId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during shutdown for {MessageBusId}: {Message}", MessageBusId, ex.Message);
        }

        _subscribers?.Clear();
        _disposedCancellationTokenSource.Cancel();

        try
        {
            await CleanupAsync().AnyContext();
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogTrace(ex, "Cleanup cancelled for {MessageBusId}", MessageBusId);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Resource already disposed during cleanup for {MessageBusId}", MessageBusId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during cleanup for {MessageBusId}: {Message}", MessageBusId, ex.Message);
        }

        _disposedCancellationTokenSource.Dispose();
    }

    public virtual void Dispose()
    {
        if (!SignalDispose())
        {
            _logger.LogTrace("MessageBus {MessageBusId} dispose was already called", MessageBusId);
            return;
        }

        _logger.LogTrace("MessageBus {MessageBusId} dispose", MessageBusId);

        try
        {
            ShutdownAsync().AnyContext().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogTrace(ex, "Shutdown cancelled for {MessageBusId}", MessageBusId);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Resource already disposed during shutdown for {MessageBusId}", MessageBusId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during shutdown for {MessageBusId}: {Message}", MessageBusId, ex.Message);
        }

        _subscribers?.Clear();
        _disposedCancellationTokenSource.Cancel();

        try
        {
            CleanupAsync().AnyContext().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogTrace(ex, "Cleanup cancelled for {MessageBusId}", MessageBusId);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Resource already disposed during cleanup for {MessageBusId}", MessageBusId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during cleanup for {MessageBusId}: {Message}", MessageBusId, ex.Message);
        }

        _disposedCancellationTokenSource.Dispose();
    }

    [DebuggerDisplay("Id: {Id} Type: {Type} CancellationToken: {CancellationToken}")]
    protected class Subscriber
    {
        private readonly ConcurrentDictionary<Type, bool> _assignableTypesCache = new();

        public string Id { get; private set; } = Guid.NewGuid().ToString("N");
        public CancellationToken CancellationToken { get; set; }
        public required Type Type { get; set; }
        public Type? GenericType { get; set; }
        public required Func<object, CancellationToken, Task> Action { get; set; }

        public bool IsAssignableFrom(Type type)
        {
            if (type is null)
                return false;

            return _assignableTypesCache.GetOrAdd(type, t =>
            {
                if (t.IsClass)
                {
                    var typedMessageType = typeof(IMessage<>).MakeGenericType(t);
                    if (Type == typedMessageType)
                        return true;
                }

                return Type.GetTypeInfo().IsAssignableFrom(t);
            });
        }
    }
}
