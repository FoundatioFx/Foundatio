using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.AsyncEx;
using Foundatio.Caching;
using Foundatio.Messaging;
using Foundatio.Resilience;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Lock;

public class CacheLockProvider : ILockProvider, IHaveLogger, IHaveLoggerFactory, IHaveTimeProvider, IHaveResiliencePolicyProvider
{
    private readonly ICacheClient _cacheClient;
    private readonly IMessageBus? _messageBus;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, ResetEventWithRefCount> _autoResetEvents = new();
    private readonly System.Threading.Lock _autoResetEventsLock = new();
    private readonly AsyncLock _lock = new();
    private bool _isSubscribed;
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Histogram<double> _lockWaitTimeHistogram;
    private readonly Counter<int> _lockTimeoutCounter;
    private readonly IResiliencePolicyProvider _resiliencePolicyProvider;
    private readonly IResiliencePolicy _resiliencePolicy;

    public CacheLockProvider(ICacheClient cacheClient, IMessageBus? messageBus, ILoggerFactory? loggerFactory = null) : this(cacheClient, messageBus, null, null, loggerFactory) { }
    public CacheLockProvider(ICacheClient cacheClient, IMessageBus? messageBus, TimeProvider? timeProvider, ILoggerFactory? loggerFactory = null) : this(cacheClient, messageBus, timeProvider, null, loggerFactory) { }

    public CacheLockProvider(ICacheClient cacheClient, IMessageBus? messageBus, TimeProvider? timeProvider, IResiliencePolicyProvider? resiliencePolicyProvider, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(cacheClient);

        _timeProvider = timeProvider ?? cacheClient.GetTimeProvider() ?? TimeProvider.System;
        _loggerFactory = loggerFactory ?? cacheClient.GetLoggerFactory() ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<CacheLockProvider>();
        _cacheClient = new ScopedCacheClient(cacheClient, "lock");
        _messageBus = messageBus;
        if (_messageBus is null)
            _logger.LogWarning("No IMessageBus registered; lock release notifications will not be distributed");

        _resiliencePolicyProvider = resiliencePolicyProvider ?? cacheClient.GetResiliencePolicyProvider() ?? DefaultResiliencePolicyProvider.Instance;
        _resiliencePolicy = _resiliencePolicyProvider.GetPolicy<CacheLockProvider, ILockProvider>(
            builder => builder.WithUnhandledException<CacheException>(),
            _logger, _timeProvider);

        _lockWaitTimeHistogram = FoundatioDiagnostics.Meter.CreateHistogram<double>("foundatio.lock.wait.time", description: "Time waiting for locks", unit: "ms");
        _lockTimeoutCounter = FoundatioDiagnostics.Meter.CreateCounter<int>("foundatio.lock.failed", description: "Number of failed attempts to acquire a lock");
    }

    ILogger IHaveLogger.Logger => _logger;
    ILoggerFactory IHaveLoggerFactory.LoggerFactory => _loggerFactory;
    TimeProvider IHaveTimeProvider.TimeProvider => _timeProvider;
    IResiliencePolicyProvider IHaveResiliencePolicyProvider.ResiliencePolicyProvider => _resiliencePolicyProvider;

    private async Task EnsureTopicSubscriptionAsync()
    {
        if (_isSubscribed || _messageBus is null)
            return;

        using (await _lock.LockAsync().AnyContext())
        {
            if (_isSubscribed)
                return;

            _logger.LogTrace("Subscribing to cache lock released");
            await _messageBus.SubscribeAsync<CacheLockReleased>(OnLockReleasedAsync).AnyContext();
            _isSubscribed = true;
            _logger.LogTrace("Subscribed to cache lock released");
        }
    }

    private Task OnLockReleasedAsync(CacheLockReleased msg, CancellationToken cancellationToken = default)
    {
        _logger.LogTrace("Got lock released message: {Resource} ({LockId})", msg.Resource, msg.LockId);

        ResetEventWithRefCount? autoResetEvent;
        lock (_autoResetEventsLock)
            _autoResetEvents.TryGetValue(msg.Resource, out autoResetEvent);

        autoResetEvent?.Target.Set();

        return Task.CompletedTask;
    }

    private AsyncAutoResetEvent RegisterWaiter(string resource)
    {
        lock (_autoResetEventsLock)
        {
            if (!_autoResetEvents.TryGetValue(resource, out var autoResetEvent))
            {
                autoResetEvent = new ResetEventWithRefCount { Target = new AsyncAutoResetEvent() };
                _autoResetEvents.Add(resource, autoResetEvent);
            }

            autoResetEvent.RefCount++;
            return autoResetEvent.Target;
        }
    }

    private void UnregisterWaiter(string resource)
    {
        lock (_autoResetEventsLock)
        {
            var autoResetEvent = _autoResetEvents[resource];
            autoResetEvent.RefCount--;
            if (autoResetEvent.RefCount is 0)
                _autoResetEvents.Remove(resource);
        }
    }

    protected virtual Activity? StartLockActivity(string resource)
    {
        var activity = FoundatioDiagnostics.ActivitySource.StartActivity("AcquireLock");
        if (activity is null)
            return null;

        activity.AddTag("resource", resource);
        activity.DisplayName = $"Lock: {resource}";

        return activity;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeUntilExpires"/> is not zero and is below 5 milliseconds. Zero requests a non-expiring lock.</exception>
    /// <remarks>A lease the cache confirmed only after it could have expired is released, and acquisition keeps trying until <paramref name="cancellationToken"/> is cancelled.</remarks>
    public Task<ILock?> TryAcquireAsync(string resource, TimeSpan? timeUntilExpires = null, bool releaseOnDispose = true, CancellationToken cancellationToken = default)
    {
        return TryAcquireImplAsync(resource, timeUntilExpires, releaseOnDispose, cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeUntilExpires"/> is not zero and is below 5 milliseconds. Zero requests a non-expiring lock.</exception>
    public async Task<ILock> AcquireAsync(string resource, TimeSpan? timeUntilExpires = null, bool releaseOnDispose = true, CancellationToken cancellationToken = default)
    {
        var l = await TryAcquireImplAsync(resource, timeUntilExpires, releaseOnDispose, cancellationToken).AnyContext();
        if (l is null)
            throw new LockAcquisitionTimeoutException(resource);

        return l;
    }

    private async Task<ILock?> TryAcquireImplAsync(string resource, TimeSpan? timeUntilExpires, bool releaseOnDispose, CancellationToken cancellationToken)
    {
        var duration = timeUntilExpires ?? ILockProvider.DefaultLeaseDuration;
        if (duration != TimeSpan.Zero && duration < CacheClientExtensions.MinimumExpiration)
            throw new ArgumentOutOfRangeException(nameof(timeUntilExpires), timeUntilExpires, "Lock duration must be zero or at least 5 milliseconds.");

        bool shouldWait = !cancellationToken.IsCancellationRequested;
        string lockId = GenerateNewLockId();

        _logger.LogDebug("Attempting to acquire lock {Resource} ({LockId})", resource, lockId);
        using var activity = StartLockActivity(resource);

        bool gotLock = false;
        AsyncAutoResetEvent? autoResetEvent = null;
        bool hasUnusedSignal = false;
        var sw = Stopwatch.StartNew();
        try
        {
            do
            {
                try
                {
                    gotLock = await TryAddLeaseAsync(resource, lockId, duration).AnyContext();
                    hasUnusedSignal = false;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error acquiring lock {Resource} ({LockId})", resource, lockId);
                }

                if (gotLock)
                    break;

                _logger.LogDebug("Failed to acquire lock {Resource} ({LockId})", resource, lockId);
                if (cancellationToken.IsCancellationRequested)
                {
                    if (shouldWait)
                        _logger.LogTrace("Cancellation requested while acquiring lock {Resource} ({LockId})", resource, lockId);

                    break;
                }

                // Register before reading the expiration: a release that came earlier leaves no expiration, so the delay is only 50ms
                autoResetEvent ??= RegisterWaiter(resource);
                if (!_isSubscribed)
                    await EnsureTopicSubscriptionAsync().AnyContext();

                var keyExpiration = _timeProvider.GetUtcNow().UtcDateTime.SafeAdd(await _cacheClient.GetExpirationAsync(resource).AnyContext() ?? TimeSpan.Zero);
                var delayAmount = keyExpiration.Subtract(_timeProvider.GetUtcNow().UtcDateTime);

                // delay a minimum of 50ms and a maximum of 3 seconds
                if (delayAmount < TimeSpan.FromMilliseconds(50))
                    delayAmount = TimeSpan.FromMilliseconds(50);
                else if (delayAmount > TimeSpan.FromSeconds(3))
                    delayAmount = TimeSpan.FromSeconds(3);

                _logger.LogTrace("Will wait {Delay:g} before retrying to acquire lock {Resource} ({LockId})", delayAmount, resource, lockId);

                // wait until we get a message saying the lock was released or 3 seconds has elapsed or cancellation has been requested
                using var linkedCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                linkedCancellationTokenSource.CancelAfter(delayAmount);

                try
                {
                    await autoResetEvent.WaitAsync(linkedCancellationTokenSource.Token).AnyContext();
                    hasUnusedSignal = true;
                }
                catch (OperationCanceledException) { }

                Thread.Yield();
            } while (!cancellationToken.IsCancellationRequested);
        }
        finally
        {
            // Only a call that waited holds a registration. Removing another caller's would make it miss the release message
            if (autoResetEvent is not null)
            {
                // A release wakes one waiter. If this call was woken but leaves without a completed retry, wake the next one
                if (hasUnusedSignal)
                    autoResetEvent.Set();

                UnregisterWaiter(resource);
            }
        }

        sw.Stop();

        _lockWaitTimeHistogram.Record(sw.Elapsed.TotalMilliseconds);

        if (!gotLock)
        {
            _lockTimeoutCounter.Add(1);

            if (cancellationToken.IsCancellationRequested)
                _logger.LogDebug("Cancellation requested for lock {Resource} ({LockId}) after {Duration:g}", resource, lockId, sw.Elapsed);
            else
                _logger.LogWarning("Failed to acquire lock {Resource} ({LockId}) after {Duration:g}", resource, lockId, sw.Elapsed);

            return null;
        }

        if (sw.Elapsed > TimeSpan.FromSeconds(5))
            _logger.LogWarning("Acquired lock {Resource} ({LockId}) after {Duration:g}", resource, lockId, sw.Elapsed);
        else
            _logger.LogDebug("Acquired lock {Resource} ({LockId}) after {Duration:g}", resource, lockId, sw.Elapsed);

        return new DisposableLock(resource, lockId, sw.Elapsed, this, _logger, releaseOnDispose);
    }

    /// <summary>
    /// Adds the lease and confirms the successful response arrived before the lease could expire.
    /// A lease consumed by a slow response is released and reported as not acquired, so the caller keeps waiting.
    /// </summary>
    private async Task<bool> TryAddLeaseAsync(string resource, string lockId, TimeSpan duration)
    {
        if (duration == TimeSpan.Zero) // no lock timeout
            return await _cacheClient.AddAsync(resource, lockId).AnyContext();

        var started = LeaseTimestamp.Capture(_timeProvider);
        if (!await _cacheClient.AddAsync(resource, lockId, duration).AnyContext())
            return false;

        if (!started.HasElapsed(duration, _timeProvider))
            return true;

        _logger.LogWarning("Lock {Resource} ({LockId}) may have expired before acquisition completed", resource, lockId);
        try
        {
            await ReleaseAsync(resource, lockId).AnyContext();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to release expired acquisition of lock {Resource} ({LockId}): {Message}", resource, lockId, ex.Message);
        }

        return false;
    }

    public async Task<bool> IsLockedAsync(string resource)
    {
        bool result = await _resiliencePolicy.ExecuteAsync(async _ => await _cacheClient.ExistsAsync(resource)).AnyContext();
        return result;
    }

    public async Task ReleaseAsync(string resource, string lockId)
    {
        _logger.LogTrace("ReleaseAsync Start: {Resource} ({LockId})", resource, lockId);

        await _resiliencePolicy.ExecuteAsync(async _ => await _cacheClient.RemoveIfEqualAsync(resource, lockId)).AnyContext();
        if (_messageBus != null)
            await _messageBus.PublishAsync(new CacheLockReleased { Resource = resource, LockId = lockId }).AnyContext();

        _logger.LogDebug("Released lock: {Resource} ({LockId})", resource, lockId);
    }

    public async Task ReleaseAsync(string resource)
    {
        _logger.LogTrace("ReleaseAsync Start: {Resource}", resource);

        await _resiliencePolicy.ExecuteAsync(async _ => await _cacheClient.RemoveAsync(resource)).AnyContext();
        if (_messageBus != null)
            await _messageBus.PublishAsync(new CacheLockReleased { Resource = resource }).AnyContext();

        _logger.LogDebug("Released lock: {Resource}", resource);
    }

    /// <inheritdoc />
    /// <exception cref="LockException">The cache rejected renewal, the cache call failed, or the response consumed the renewed lease duration.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The supplied duration is less than 5 milliseconds.</exception>
    public async Task RenewAsync(string resource, string lockId, TimeSpan? timeUntilExpires = null)
    {
        var duration = timeUntilExpires ?? ILockProvider.DefaultLeaseDuration;
        if (duration < CacheClientExtensions.MinimumExpiration)
            throw new ArgumentOutOfRangeException(nameof(timeUntilExpires), timeUntilExpires, "Lock renewal duration must be at least 5 milliseconds.");

        _logger.LogDebug("Renewing lock {Resource} ({LockId}) for {Duration:g}", resource, lockId, duration);
        LeaseTimestamp? started;
        try
        {
            started = await _resiliencePolicy.ExecuteAsync<LeaseTimestamp?>(async _ =>
            {
                var attempt = LeaseTimestamp.Capture(_timeProvider);
                bool renewed = await _cacheClient.ReplaceIfEqualAsync(resource, lockId, lockId, duration).AnyContext();
                return renewed ? attempt : null;
            }).AnyContext();
        }
        catch (Exception ex)
        {
            // A failed cache call leaves ownership unknown, so callers get the same signal as a rejected renewal.
            throw new LockException($"Unable to renew lock {resource} ({lockId}): ownership is no longer assured.", ex);
        }

        if (started is null || started.Value.HasElapsed(duration, _timeProvider))
            throw new LockException($"Unable to renew lock {resource} ({lockId}): ownership is no longer assured.");
    }

    private class ResetEventWithRefCount
    {
        public int RefCount { get; set; }
        public required AsyncAutoResetEvent Target { get; set; }
    }

    private static string _allowedChars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private static Random _rng = new();

    private string GenerateNewLockId()
    {
        char[] chars = new char[16];

        for (int i = 0; i < 16; ++i)
            chars[i] = _allowedChars[_rng.Next(62)];

        return new string(chars, 0, 16);
    }
}

public class CacheLockReleased
{
    public required string Resource { get; set; }
    public string? LockId { get; set; }
}
