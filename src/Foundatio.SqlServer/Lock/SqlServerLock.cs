using System;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;

namespace Foundatio.Lock;

/// <summary>A lock <see cref="SqlServerLockProvider"/> holds.</summary>
internal sealed class SqlServerLock(SqlServerLockProvider provider, string resource, string lockId, DateTime acquiredTimeUtc, TimeSpan timeWaitedForLock, bool releaseOnDispose) : ILock
{
    private int _released;
    private int _renewalCount;

    public string LockId { get; } = lockId;
    public string Resource { get; } = resource;
    public DateTime AcquiredTimeUtc { get; } = acquiredTimeUtc;
    public TimeSpan TimeWaitedForLock { get; } = timeWaitedForLock;
    public int RenewalCount => Volatile.Read(ref _renewalCount);

    public async Task RenewAsync(TimeSpan? timeUntilExpires = null)
    {
        await provider.RenewAsync(Resource, LockId, timeUntilExpires).AnyContext();
        Interlocked.Increment(ref _renewalCount);
    }

    public Task ReleaseAsync()
    {
        return Interlocked.Exchange(ref _released, 1) == 0 ? provider.ReleaseAsync(Resource, LockId) : Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (releaseOnDispose)
            await ReleaseAsync().AnyContext();
    }
}
