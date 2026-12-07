using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Utility;

/// <summary>
/// The lease state <see cref="LeaseTracker{TLease, TOutcome}"/> keeps for one tracked item. Times are in the tracker's
/// units (see <see cref="LeaseTracker{TLease, TOutcome}.Now"/>). Read and written under the tracker's lock, except <see cref="LostAt"/>,
/// which can be read without it.
/// </summary>
internal abstract class TrackedLease
{
    private long _lostAt = Int64.MaxValue;

    /// <summary>Whether the tracker holds the item and renews its lease.</summary>
    internal bool Tracked { get; set; }

    /// <summary>When the next renewal is due.</summary>
    internal long RenewAt { get; set; }

    /// <summary>When the lease counts as lost unless it was renewed: a margin before it ends.</summary>
    internal long LostAt
    {
        get => Volatile.Read(ref _lostAt);
        set => Volatile.Write(ref _lostAt, value);
    }

    /// <summary>The renewal in flight, if any.</summary>
    internal Task? Renewal { get; set; }

    /// <summary>Cancels the renewal in flight: at its timeout, when the item is untracked, or when its lease is lost.</summary>
    internal CancellationTokenSource? RenewalCancellation { get; set; }
}

/// <summary>
/// Renews the leases of many items with a single timer, for the message processor's deliveries and the job worker's
/// runs. An item finished within a renewal interval never makes a renewal. Each renewal call gets half of what is
/// left before its lease counts as lost (between <see cref="MinRenewTimeout"/> and <see cref="MaxRenewTimeout"/>),
/// so a call that hangs times out with room to retry it. When leases expire, an item whose lease could not be renewed
/// by <see cref="TrackedLease.LostAt"/> is untracked and handed to <see cref="OnLeaseExpired"/>. Subclasses decide the
/// lease policy: how long a lease is, when to renew, and what a renewal's outcome does.
/// </summary>
/// <typeparam name="TLease">The tracked item.</typeparam>
/// <typeparam name="TOutcome">What a renewal returned, passed from <see cref="RenewCoreAsync"/> to the subclass's handlers.</typeparam>
internal abstract class LeaseTracker<TLease, TOutcome> : IDisposable where TLease : TrackedLease where TOutcome : struct
{
    /// <summary>The most a lease counts as lost before it ends; a quarter of the lease when that is less.</summary>
    protected static readonly TimeSpan MaxLeaseMargin = TimeSpan.FromSeconds(5);

    protected static readonly TimeSpan MinRenewTimeout = TimeSpan.FromMilliseconds(500);
    protected static readonly TimeSpan MaxRenewTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Renewals due this close together are made on one timer callback.</summary>
    private static readonly TimeSpan TimerResolution = TimeSpan.FromMilliseconds(5);

    private readonly HashSet<TLease> _leases = [];
    private readonly ITimer _timer;
    private readonly bool _leasesExpire;
    private readonly bool _wallClock;
    private readonly TimeProvider _renewalTimeoutClock;
    private readonly long _timerResolution;
    private long _timerDueAt = Int64.MaxValue;
    private bool _disposed;

    /// <param name="timeProvider">The clock leases are measured on.</param>
    /// <param name="leasesExpire">Whether a lease that is not renewed in time is lost; without it, <see cref="TrackedLease.LostAt"/> is ignored.</param>
    /// <param name="wallClock">
    /// Measures leases on <see cref="TimeProvider.GetUtcNow"/>, in UTC ticks, as brokers that report a lease's end do;
    /// otherwise on <see cref="TimeProvider.GetTimestamp"/>, which never jumps.
    /// </param>
    /// <param name="renewalTimeoutClock">The clock a renewal call's timeout runs on.</param>
    protected LeaseTracker(TimeProvider timeProvider, bool leasesExpire, bool wallClock, TimeProvider renewalTimeoutClock)
    {
        TimeProvider = timeProvider;
        _leasesExpire = leasesExpire;
        _wallClock = wallClock;
        _renewalTimeoutClock = renewalTimeoutClock;
        _timerResolution = ToUnits(TimerResolution);

        // Renewals must not run in the context (activity, message or job context) of whoever created the tracker.
        if (ExecutionContext.IsFlowSuppressed())
        {
            _timer = CreateTimer();
        }
        else
        {
            using (ExecutionContext.SuppressFlow())
                _timer = CreateTimer();
        }
    }

    protected TimeProvider TimeProvider { get; }

    /// <summary>Guards the tracked items and their lease state.</summary>
    protected object Sync { get; } = new();

    /// <summary>The tracked items; read under <see cref="Sync"/>.</summary>
    protected IReadOnlyCollection<TLease> LeasesLocked => _leases;

    protected bool IsDisposedLocked => _disposed;

    /// <summary>A quarter of <paramref name="lease"/>, at most <see cref="MaxLeaseMargin"/>: how long before its end a lease counts as lost.</summary>
    protected static TimeSpan GetLeaseMargin(TimeSpan lease) => TimeSpan.FromTicks(Math.Min(lease.Ticks / 4, MaxLeaseMargin.Ticks));

    /// <summary>Now, in the units lease times are kept in: UTC ticks on the wall clock, or <see cref="TimeProvider"/> timestamps.</summary>
    protected long Now() => _wallClock ? TimeProvider.GetUtcNow().UtcTicks : TimeProvider.GetTimestamp();

    /// <summary><paramref name="span"/> in lease time units.</summary>
    protected long ToUnits(TimeSpan span) => _wallClock ? span.Ticks : (long)(span.Ticks * ((double)TimeProvider.TimestampFrequency / TimeSpan.TicksPerSecond));

    /// <summary>A duration in lease time units as a <see cref="TimeSpan"/>.</summary>
    protected TimeSpan ToTimeSpan(long duration) => _wallClock ? TimeSpan.FromTicks(duration) : TimeSpan.FromTicks((long)(duration * ((double)TimeSpan.TicksPerSecond / TimeProvider.TimestampFrequency)));

    /// <summary>Renews <paramref name="lease"/>. Never throws: errors and timeouts are part of the outcome.</summary>
    protected abstract Task<TOutcome> RenewCoreAsync(TLease lease, CancellationToken cancellationToken);

    /// <summary>
    /// Applies a renewal's <paramref name="outcome"/> to a still tracked <paramref name="lease"/>, under <see cref="Sync"/>:
    /// sets its next <see cref="TrackedLease.RenewAt"/> and <see cref="TrackedLease.LostAt"/>, and may record in
    /// <paramref name="outcome"/> what <see cref="OnRenewed"/> should do. Returns false to stop tracking it.
    /// </summary>
    protected abstract bool OnRenewedLocked(TLease lease, ref TOutcome outcome, long started, long now);

    /// <summary>After <see cref="OnRenewedLocked"/>, outside the lock: logs, or cancels the item's work.</summary>
    protected abstract void OnRenewed(TLease lease, in TOutcome outcome);

    /// <summary>Marks an item whose lease ran out lost, under <see cref="Sync"/>; it is no longer tracked.</summary>
    protected virtual void OnLeaseExpiringLocked(TLease lease)
    {
    }

    /// <summary>After <see cref="OnLeaseExpiringLocked"/>, outside the lock: logs, and cancels the item's work.</summary>
    protected abstract void OnLeaseExpired(TLease lease);

    /// <summary>Called by <see cref="UntrackAsync"/> under <see cref="Sync"/>; returns true when the lease is to be treated as expired.</summary>
    protected virtual bool OnUntrackingLocked(TLease lease) => false;

    /// <summary>Starts tracking <paramref name="lease"/>, whose <see cref="TrackedLease.RenewAt"/> and <see cref="TrackedLease.LostAt"/> are set.</summary>
    protected void TrackLocked(TLease lease, long now)
    {
        lease.Tracked = true;
        _leases.Add(lease);
        ScheduleLocked(_leasesExpire ? Math.Min(lease.RenewAt, lease.LostAt) : lease.RenewAt, now);
    }

    /// <summary>Stops tracking <paramref name="lease"/> without waiting for its renewal; returns the renewal's cancellation to cancel outside the lock.</summary>
    protected CancellationTokenSource? RemoveLocked(TLease lease)
    {
        lease.Tracked = false;
        _leases.Remove(lease);
        return lease.RenewalCancellation;
    }

    /// <summary>Stops renewing <paramref name="lease"/>, cancelling and waiting for a renewal in flight.</summary>
    public async Task UntrackAsync(TLease lease)
    {
        Task? renewal;
        CancellationTokenSource? cancellation;
        bool expired;
        lock (Sync)
        {
            if (!lease.Tracked)
                return;

            expired = OnUntrackingLocked(lease);
            renewal = lease.Renewal;
            cancellation = RemoveLocked(lease);
        }

        if (expired)
            OnLeaseExpired(lease);

        if (renewal is null)
            return;

        TryCancel(cancellation);
        await renewal.AnyContext();
    }

    public virtual void Dispose()
    {
        List<CancellationTokenSource> renewals = [];
        lock (Sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            foreach (var lease in _leases)
            {
                lease.Tracked = false;
                if (lease.RenewalCancellation is { } cancellation)
                    renewals.Add(cancellation);
            }

            _leases.Clear();
        }

        _timer.Dispose();
        foreach (var cancellation in renewals)
            TryCancel(cancellation);
    }

    protected void ScheduleLocked(long dueAt, long now)
    {
        if (_disposed || dueAt >= _timerDueAt)
            return;

        _timerDueAt = dueAt;
        var delay = ToTimeSpan(dueAt - now);

        // Never zero: a fake time provider fires a due timer synchronously, inside this lock.
        _timer.Change(delay < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : delay, Timeout.InfiniteTimeSpan);
    }

    protected static void TryCancel(CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private ITimer CreateTimer() => TimeProvider.CreateTimer(static state => ((LeaseTracker<TLease, TOutcome>)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void OnTimer()
    {
        List<TLease>? expired = null;
        List<CancellationTokenSource>? renewals = null;
        lock (Sync)
        {
            _timerDueAt = Int64.MaxValue;
            if (_disposed)
                return;

            long now = Now();
            long next = Int64.MaxValue;
            foreach (var lease in _leases)
            {
                if (_leasesExpire)
                {
                    if (lease.LostAt <= now + _timerResolution)
                    {
                        (expired ??= []).Add(lease);
                        continue;
                    }

                    next = Math.Min(next, lease.LostAt);
                }

                if (lease.Renewal is not null)
                    continue;

                if (lease.RenewAt <= now + _timerResolution)
                    StartRenewalLocked(lease, now);
                else
                    next = Math.Min(next, lease.RenewAt);
            }

            if (expired is not null)
            {
                foreach (var lease in expired)
                {
                    OnLeaseExpiringLocked(lease);
                    if (RemoveLocked(lease) is { } cancellation)
                        (renewals ??= []).Add(cancellation);
                }
            }

            if (next != Int64.MaxValue)
                ScheduleLocked(next, now);
        }

        if (expired is null)
            return;

        foreach (var lease in expired)
            OnLeaseExpired(lease);

        // A renewal still in flight finds its item untracked and leaves it lost.
        if (renewals is not null)
        {
            foreach (var cancellation in renewals)
                TryCancel(cancellation);
        }
    }

    private void StartRenewalLocked(TLease lease, long now)
    {
        // Half the time left before the lease counts as lost, so a call that hangs times out with room to retry it.
        var timeout = lease.LostAt == Int64.MaxValue ? MaxRenewTimeout : ToTimeSpan(Math.Max(0, lease.LostAt - now) / 2);
        timeout = timeout < MinRenewTimeout ? MinRenewTimeout : timeout > MaxRenewTimeout ? MaxRenewTimeout : timeout;

        var cancellation = new CancellationTokenSource(timeout, _renewalTimeoutClock);
        lease.RenewalCancellation = cancellation;
        lease.Renewal = Task.Run(() => RenewAsync(lease, cancellation), CancellationToken.None);
    }

    private async Task RenewAsync(TLease lease, CancellationTokenSource cancellation)
    {
        long started = Now();
        var outcome = await RenewCoreAsync(lease, cancellation.Token).AnyContext();

        bool tracked;
        lock (Sync)
        {
            lease.Renewal = null;
            lease.RenewalCancellation = null;
            tracked = lease.Tracked;
            if (tracked)
            {
                long now = Now();
                if (!OnRenewedLocked(lease, ref outcome, started, now))
                    RemoveLocked(lease);
                else
                    ScheduleLocked(_leasesExpire ? Math.Min(lease.RenewAt, lease.LostAt) : lease.RenewAt, now);
            }
        }

        cancellation.Dispose();
        if (tracked)
            OnRenewed(lease, outcome);
    }
}
