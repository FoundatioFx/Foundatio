# Locks

Locks ensure a resource is only accessed by one consumer at any given time. Foundatio provides distributed locking implementations through the `ILockProvider` interface.

## The ILockProvider Interface

[View source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio/Lock/ILockProvider.cs)

```csharp
public interface ILockProvider
{
    Task<ILock> AcquireAsync(string resource, TimeSpan? timeUntilExpires = null,
                              bool releaseOnDispose = true,
                              CancellationToken cancellationToken = default);
    Task<ILock?> TryAcquireAsync(string resource, TimeSpan? timeUntilExpires = null,
                                  bool releaseOnDispose = true,
                                  CancellationToken cancellationToken = default);
    Task<bool> IsLockedAsync(string resource);
    Task ReleaseAsync(string resource, string lockId);
    Task ReleaseAsync(string resource);
    Task RenewAsync(string resource, string lockId, TimeSpan? timeUntilExpires = null);
}

public interface ILock : IAsyncDisposable
{
    Task RenewAsync(TimeSpan? timeUntilExpires = null);
    Task ReleaseAsync();
    string LockId { get; }
    string Resource { get; }
    DateTime AcquiredTimeUtc { get; }
    TimeSpan TimeWaitedForLock { get; }
    int RenewalCount { get; }
}
```

### Choosing Between `AcquireAsync` and `TryAcquireAsync`

`ILockProvider` exposes two acquisition shapes:

| API | Returns | Use when |
| --- | --- | --- |
| `AcquireAsync` | `Task<ILock>` — throws `LockAcquisitionTimeoutException` on failure | The work cannot safely run without the lock — failure is genuinely exceptional |
| `TryAcquireAsync` | `Task<ILock?>` — `null` on failure | Lock unavailability is a normal control-flow outcome (best-effort dedupe, opportunistic work) |

Both are interface methods backed by the same acquisition logic — pick whichever one matches the caller's intent. `AcquireAsync` is the safer default: there is no null return to forget about, so the type system makes "ran the work without holding the lock" impossible to write by accident.

## Implementations

### CacheLockProvider

Uses a cache client and message bus for distributed locking:

[View source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio/Lock/CacheLockProvider.cs)

```csharp
using Foundatio.Lock;
using Foundatio.Caching;
using Foundatio.Messaging;

var cache = new InMemoryCacheClient();
var messageBus = new InMemoryMessageBus();
var locker = new CacheLockProvider(cache, messageBus);

await using var lck = await locker.TryAcquireAsync("my-resource");
if (lck is not null)
{
    // Exclusive access to resource
    await DoExclusiveWorkAsync();
}
```

With Redis for production:

```csharp
var redis = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
var cache = new RedisCacheClient(o => o.ConnectionMultiplexer = redis);
var messageBus = new RedisMessageBus(o => o.Subscriber = redis.GetSubscriber());
var locker = new CacheLockProvider(cache, messageBus);
```

### ThrottlingLockProvider

Limits the number of operations within a time period:

[View source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio/Lock/ThrottlingLockProvider.cs)

```csharp
using Foundatio.Lock;

var throttledLocker = new ThrottlingLockProvider(
    cache,
    maxHitsPerPeriod: 10,                   // Maximum locks allowed
    throttlingPeriod: TimeSpan.FromMinutes(1) // Per time period
);

// Only allows 10 operations per minute across all instances.
// acquireTimeout: TimeSpan.Zero makes a single attempt and returns null when the limit is reached.
var lck = await throttledLocker.TryAcquireAsync("api-rate-limit", acquireTimeout: TimeSpan.Zero);
if (lck is not null)
{
    await CallExternalApiAsync();
    await lck.ReleaseAsync();
}
else
{
    // Rate limited
    throw new TooManyRequestsException();
}
```

::: warning Waiting vs. rejecting
When the limit for the current period has been reached, `ThrottlingLockProvider` waits for the next period and tries again. A call that has no timeout and no cancellable token, such as `TryAcquireAsync("resource")`, therefore does not return `null` when the limit is reached. It waits until a slot is available and then succeeds.

`TryAcquireAsync` only returns `null` once the acquire timeout elapses or the `CancellationToken` is cancelled:

- Pass `acquireTimeout: TimeSpan.Zero` (or an already-cancelled token) to make a single attempt and reject immediately. Use this when you want to return an error, such as HTTP 429, instead of waiting.
- Pass a bounded `acquireTimeout` or a token with a deadline to wait for a slot for at most that long.
- Omit the timeout only when waiting for the next period is the behavior you want.
:::

### ScopedLockProvider

Prefixes all lock keys with a scope:

[View source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio/Lock/ScopedLockProvider.cs)

```csharp
using Foundatio.Lock;

var baseLock = new CacheLockProvider(cache, messageBus);
var tenantLock = new ScopedLockProvider(baseLock, "tenant:abc");

// Lock key becomes: "tenant:abc:resource-1"
await using var lck = await tenantLock.TryAcquireAsync("resource-1");
```

## Basic Usage

### Acquire and Release

```csharp
var locker = new CacheLockProvider(cache, messageBus);

// Best-effort acquire — null when held elsewhere
var lck = await locker.TryAcquireAsync("my-resource");

if (lck is not null)
{
    try
    {
        // Do exclusive work
        await ProcessAsync();
    }
    finally
    {
        // Always release
        await lck.ReleaseAsync();
    }
}
```

### Using Dispose Pattern

The recommended pattern uses `await using` for automatic release:

```csharp
await using var lck = await locker.TryAcquireAsync("my-resource");
if (lck is not null)
{
    // Lock is automatically released when scope ends
    await DoExclusiveWorkAsync();
}
```

### Non-Blocking Acquire

Try to acquire without waiting:

```csharp
await using var lck = await locker.TryAcquireAsync("my-resource");
if (lck is null)
{
    // Resource is locked by another process
    return;
}

// Got the lock
await DoWorkAsync();
```

### Blocking Acquire with Timeout

Wait up to a timeout, throwing on failure:

```csharp
try
{
    await using var lck = await locker.AcquireAsync(
        "my-resource",
        acquireTimeout: TimeSpan.FromSeconds(30));

    await DoWorkAsync();
}
catch (LockAcquisitionTimeoutException)
{
    // Lock could not be acquired before the timeout elapsed.
    _logger.LogWarning("Timed out waiting for lock");
}
```

If the failure is expected control flow, prefer `TryAcquireAsync` so you don't pay for an exception:

```csharp
await using var lck = await locker.TryAcquireAsync(
    "my-resource",
    acquireTimeout: TimeSpan.FromSeconds(30));

if (lck is null)
{
    _logger.LogWarning("Could not acquire lock");
    return;
}

await DoWorkAsync();
```

## Lock Expiration

### Setting Expiration

Locks expire automatically to prevent deadlocks:

```csharp
// Lock expires after 5 minutes
await using var lck = await locker.TryAcquireAsync(
    "my-resource",
    timeUntilExpires: TimeSpan.FromMinutes(5)
);
```

### Renewing a cache-backed lock between batches

For a long-running import, renew before starting each batch. If renewal throws, the loop exits before the next batch starts.

```csharp
var leaseDuration = TimeSpan.FromMinutes(1);
await using var lease = await locker.AcquireAsync("import", leaseDuration, cancellationToken: stoppingToken);

foreach (var batch in batches)
{
    stoppingToken.ThrowIfCancellationRequested();
    await lease.RenewAsync(leaseDuration);
    await ProcessBatchAsync(batch, stoppingToken);
}
```

Choose a lease long enough for renewal latency, one batch, and scheduling delays. A process pause can still outlast the lease. For writes that must reject a stale owner, enforce ownership at the destination.

Cache-backed renewal requires at least 5 milliseconds. For acquisition, zero requests a non-expiring lock. Other durations below 5 milliseconds throw before touching the cache. When a successful acquisition response takes the whole lease lifetime, the lease is released and acquisition keeps trying until the cancellation token is cancelled.

Cache-backed renewal throws `LockException` when the cache rejects the renewal, when the cache call fails, or when the response takes the whole lease lifetime. A cache error is the inner exception. In each case ownership is no longer assured, so stop the protected work.

### Automatic renewal for a long operation

When work has no batch boundary, renew the lease on a timer and pass a cancellation token to the operation. Start the timer before acquisition so a slow acquisition counts toward the first renewal interval.

```csharp
var leaseDuration = TimeSpan.FromMinutes(2);
using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
await using var lease = await locker.AcquireAsync("import", leaseDuration, cancellationToken: stoppingToken);
using var work = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

await Task.WhenAll(RenewLeaseAsync(), RunWorkAsync());

async Task RenewLeaseAsync()
{
    try
    {
        while (await timer.WaitForNextTickAsync(work.Token))
            await lease.RenewAsync(leaseDuration);
    }
    finally
    {
        await work.CancelAsync();
    }
}

async Task RunWorkAsync()
{
    try
    {
        await VeryLongRunningOperationAsync(work.Token);
    }
    finally
    {
        timer.Dispose();
    }
}
```

A renewal failure cancels cooperative work. Finishing the work stops the timer, and both tasks finish before the lease is released. A paused process can still outlive its lease. Enforce ownership at the destination when a stale write must be rejected.

### Acquiring multiple resources

Use the multi-resource overload when work requires every resource. It returns a collection only after every individual acquisition succeeds and the provider checks the lease times.

```csharp
await using var lck = await locker.TryAcquireAsync(
    ["account:1", "account:2"],
    timeUntilExpires: TimeSpan.FromMinutes(5),
    acquireTimeout: TimeSpan.FromSeconds(10));

if (lck is null)
    return;

await TransferAsync();
```

Resources are acquired one at a time in ordinal order. Duplicates are ignored. Earlier versions sorted using the worker's current culture. With `en-US`, the older version takes `ä` before `z`, and the newer version takes `z` first. If your keys can sort differently, drain workers using the old order before starting workers using the new order. Otherwise each can hold a key the other needs. With non-expiring locks and no acquisition timeout, both can wait indefinitely.

Use a cache that retains live lock keys until release or expiration. Evicting a key can let another caller acquire the same resource, even before the collection is returned. The final elapsed-time check cannot detect eviction or force-release.

Each acquisition receives the same cancellation token. If a member is unavailable, a renewal reports lost ownership, or a lease reaches its expiration bound, `TryAcquireAsync` returns `null` and `AcquireAsync` throws `LockAcquisitionTimeoutException`. Other provider exceptions propagate, including when a parallel renewal also reports lost ownership.

Every failure triggers a release attempt for every acquired member. Cleanup errors are logged. A failed release can leave a lock held until expiration, or until explicit recovery for a non-expiring lock. Disposing a successful collection explicitly releases its members even when `releaseOnDispose` is `false`.

## Common Patterns

### Singleton Processing

Ensure only one instance processes a resource:

```csharp
public async Task ProcessOrderAsync(int orderId)
{
    await using var lck = await _locker.TryAcquireAsync($"order:{orderId}");

    if (lck is null)
    {
        _logger.LogInformation("Order {OrderId} is being processed elsewhere", orderId);
        return;
    }

    // Only one instance processes this order
    await DoProcessingAsync(orderId);
}
```

### Leader Election

Elect a single instance for a job:

```csharp
public async Task RunAsLeaderAsync(CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        await using var lck = await _locker.TryAcquireAsync("leader:job-runner");

        if (lck is not null)
        {
            _logger.LogInformation("This instance is now the leader");

            // Keep renewing while leading
            while (!ct.IsCancellationRequested)
            {
                await DoLeaderWorkAsync();
                await lck.RenewAsync();
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        else
        {
            // Not leader, wait and try again
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }
}
```

### Preventing Duplicate Operations

```csharp
public async Task<Order> CreateOrderAsync(CreateOrderRequest request)
{
    // Prevent duplicate orders for same customer; throw if we can't lock.
    await using var lck = await _locker.AcquireAsync(
        $"create-order:{request.CustomerId}",
        timeUntilExpires: TimeSpan.FromSeconds(30),
        acquireTimeout: TimeSpan.FromSeconds(5)
    );

    // Check for recent duplicates
    var recentOrder = await _db.GetRecentOrderAsync(request.CustomerId);
    if (recentOrder != null && recentOrder.IsSimilar(request))
    {
        throw new DuplicateOrderException();
    }

    return await _db.CreateOrderAsync(request);
}
```

### Using TryUsingAsync Extension

Simplified pattern for lock-protected operations:

```csharp
var success = await locker.TryUsingAsync(
    "my-resource",
    async ct =>
    {
        await DoExclusiveWorkAsync(ct);
    },
    timeUntilExpires: TimeSpan.FromMinutes(5),
    cancellationToken
);

if (!success)
{
    _logger.LogWarning("Could not acquire lock");
}
```

## Rate Limiting with ThrottlingLockProvider

### API Rate Limiting

```csharp
public class RateLimitedApiClient
{
    private readonly ThrottlingLockProvider _throttler;
    private readonly HttpClient _client;

    public RateLimitedApiClient(ICacheClient cache, HttpClient client)
    {
        _throttler = new ThrottlingLockProvider(
            cache,
            maxHitsPerPeriod: 100,                      // 100 requests
            throttlingPeriod: TimeSpan.FromMinutes(1)   // per minute
        );
        _client = client;
    }

    public async Task<T> GetAsync<T>(string endpoint)
    {
        // Single attempt: returns null immediately when the limit is reached
        await using var lck = await _throttler.TryAcquireAsync("external-api", acquireTimeout: TimeSpan.Zero);

        if (lck is null)
        {
            throw new RateLimitExceededException();
        }

        var response = await _client.GetAsync(endpoint);
        return await response.Content.ReadFromJsonAsync<T>();
    }
}
```

### Per-User Rate Limiting

```csharp
public async Task<IActionResult> ProcessRequest(string userId)
{
    // 10 requests per minute per user; reject instead of waiting for the next period
    await using var lck = await _throttler.TryAcquireAsync($"user:{userId}:api", acquireTimeout: TimeSpan.Zero);

    if (lck is null)
    {
        return StatusCode(429, "Too many requests");
    }

    return Ok(await ProcessAsync());
}
```

## Dependency Injection

### Basic Registration

```csharp
services.AddSingleton<ICacheClient, InMemoryCacheClient>();
services.AddSingleton<IMessageBus, InMemoryMessageBus>();

services.AddSingleton<ILockProvider>(sp =>
    new CacheLockProvider(
        sp.GetRequiredService<ICacheClient>(),
        sp.GetRequiredService<IMessageBus>()
    )
);
```

### With Redis

```csharp
services.AddSingleton<IConnectionMultiplexer>(sp =>
    ConnectionMultiplexer.Connect("localhost:6379")
);

services.AddSingleton<ICacheClient>(sp =>
    new RedisCacheClient(o =>
        o.ConnectionMultiplexer = sp.GetRequiredService<IConnectionMultiplexer>()
    )
);

services.AddSingleton<IMessageBus>(sp =>
    new RedisMessageBus(o =>
        o.Subscriber = sp.GetRequiredService<IConnectionMultiplexer>().GetSubscriber()
    )
);

services.AddSingleton<ILockProvider>(sp =>
    new CacheLockProvider(
        sp.GetRequiredService<ICacheClient>(),
        sp.GetRequiredService<IMessageBus>()
    )
);
```

### Multiple Lock Providers

```csharp
// General-purpose locking
services.AddKeyedSingleton<ILockProvider>("general", (sp, _) =>
    new CacheLockProvider(
        sp.GetRequiredService<ICacheClient>(),
        sp.GetRequiredService<IMessageBus>()
    )
);

// Rate limiting
services.AddKeyedSingleton<ILockProvider>("throttle", (sp, _) =>
    new ThrottlingLockProvider(
        sp.GetRequiredService<ICacheClient>(),
        maxHitsPerPeriod: 100,
        throttlingPeriod: TimeSpan.FromMinutes(1)
    )
);
```

## Best Practices

### 1. Pick the API That Matches Your Intent

If failure to acquire is **normal control flow** (best-effort dedupe, opportunistic work), call `TryAcquireAsync` and check for `null`. If failure is **genuinely exceptional** (the work cannot run safely without the lock), call `AcquireAsync` and let it throw.

```csharp
// ✅ Best-effort: skip work when lock is held elsewhere
await using var lck = await locker.TryAcquireAsync("resource");
if (lck is null)
    return;

await DoWork();

// ✅ Required lock: throw if we can't get it
await using var lck = await locker.AcquireAsync("resource",
    acquireTimeout: TimeSpan.FromSeconds(5));
await DoWork();
// ↑ If acquisition fails, LockAcquisitionTimeoutException propagates.
```

::: warning
Do not catch `LockAcquisitionTimeoutException` to convert "couldn't acquire" into a normal control-flow path — that is exactly the case `TryAcquireAsync` is designed for. Use the right method up front.
:::

### 2. Common Patterns

**Pattern: Skip Processing (best-effort)**

```csharp
public async Task TryProcessOrderAsync(int orderId)
{
    await using var lck = await _locker.TryAcquireAsync($"order:{orderId}");

    if (lck is null)
    {
        _logger.LogDebug("Order {OrderId} is locked, skipping", orderId);
        return;
    }

    await DoProcessingAsync(orderId);
}
```

**Pattern: Required Lock (throws)**

```csharp
public async Task ProcessOrderAsync(int orderId)
{
    // Throws LockAcquisitionTimeoutException if the lock can't be acquired.
    await using var lck = await _locker.AcquireAsync(
        $"order:{orderId}",
        acquireTimeout: TimeSpan.FromSeconds(30));

    await DoProcessingAsync(orderId);
}
```

**Pattern: Wait with Cancellation**

```csharp
public async Task ProcessOrderAsync(int orderId, CancellationToken ct)
{
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

    await using var lck = await _locker.AcquireAsync(
        $"order:{orderId}",
        cancellationToken: timeoutCts.Token);

    await DoProcessingAsync(orderId);
}
```

**Pattern: Return Result (best-effort)**

```csharp
public async Task<LockResult<T>> TryWithLockAsync<T>(string resource, Func<Task<T>> work)
{
    await using var lck = await _locker.TryAcquireAsync(resource);

    if (lck is null)
        return LockResult<T>.NotAcquired();

    var result = await work();
    return LockResult<T>.Success(result);
}
```

### 3. Use Meaningful Lock Names

```csharp
// ✅ Good: Descriptive, hierarchical
await locker.TryAcquireAsync($"order:process:{orderId}");
await locker.TryAcquireAsync($"user:{userId}:balance:update");

// ❌ Bad: Generic, ambiguous
await locker.TryAcquireAsync("lock1");
await locker.TryAcquireAsync("resource");
```

### 4. Set Appropriate Expiration

```csharp
// Match expiration to expected operation duration + buffer
await locker.TryAcquireAsync("quick-op", TimeSpan.FromSeconds(30));   // 10s operation + buffer
await locker.TryAcquireAsync("long-op", TimeSpan.FromMinutes(10));    // 5min operation + buffer
```

::: tip Default Expiration
If no expiration is specified, `CacheLockProvider` defaults to 20 minutes. Always set an explicit expiration based on your expected operation duration.
:::

### 5. Prefer `await using` Pattern

Locks implement `IAsyncDisposable`. Using `await using` ensures the lock is released even if an exception occurs:

```csharp
// ✅ Good: Automatic release on dispose
await using var lck = await locker.TryAcquireAsync("resource");

if (lck is null)
    return;

await DoWork();
// Lock is automatically released when scope ends

// ✅ Good: Manual release when needed
var lck = await locker.TryAcquireAsync("resource", releaseOnDispose: false);

if (lck is null)
    return;

try
{
    await DoWork();
}
finally
{
    await lck.ReleaseAsync();
}

// ❌ Bad: Not using dispose pattern
var lck = await locker.TryAcquireAsync("resource");

if (lck is null)
    return;

await DoWork();
// Lock may not be released if DoWork throws!
```

### 6. Use Scoped Locks for Multi-Tenant

```csharp
var tenantLock = new ScopedLockProvider(baseLock, $"tenant:{tenantId}");
// All locks are isolated per tenant
```

## Lock Information

Access lock metadata:

```csharp
await using var lck = await locker.TryAcquireAsync("resource");
if (lck is not null)
{
    Console.WriteLine($"Lock ID: {lck.LockId}");
    Console.WriteLine($"Resource: {lck.Resource}");
    Console.WriteLine($"Acquired: {lck.AcquiredTimeUtc}");
    Console.WriteLine($"Wait time: {lck.TimeWaitedForLock}");
    Console.WriteLine($"Renewals: {lck.RenewalCount}");
}
```

## Next Steps

- [Caching](./caching) - Cache implementations used by locks
- [Messaging](./messaging) - Message bus used for lock coordination
- [Jobs](./jobs) - Background jobs with distributed locking
- [Resilience](./resilience) - Retry policies for lock acquisition
- [Serialization](./serialization) - Serializer configuration and performance
