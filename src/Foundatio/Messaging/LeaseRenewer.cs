using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging;

/// <summary>
/// Renews the leases of one processor's unsettled deliveries with a single timer. A delivery is tracked from the moment
/// it is received until it is settled, so messages waiting behind an earlier message of their group keep their lease
/// too. Deliveries settled within a renewal interval never touch the timer, and a failed renewal is retried quickly,
/// well before the lease runs out. When the transport reports the broker's own lease end in
/// <see cref="IncomingMessage.LeaseExpiresAt"/>, renewals and retries follow it instead of the requested lease.
/// With <see cref="TransportCapabilities.LeaseExpiration"/>, a delivery whose lease could not be renewed by shortly
/// before it ends is marked lost, as the job worker does with a job's lease: its handler is cancelled and it is never
/// settled, since the broker may already have given it to another consumer.
/// </summary>
internal sealed class LeaseRenewer : LeaseTracker<MessageDelivery, LeaseRenewer.Outcome>
{
    private static readonly TimeSpan OwnershipCheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly long _leaseDuration;
    private readonly long _interval;
    private readonly long _margin;
    private readonly long _ownershipCheckInterval;
    private readonly long _firstRetryDelay;
    private readonly bool _leaseExpiration;
    private readonly ILogger _logger;

    public LeaseRenewer(TimeSpan leaseDuration, bool leaseExpiration, TimeProvider timeProvider, ILogger logger)
        : base(timeProvider, leaseExpiration, wallClock: true, renewalTimeoutClock: System.TimeProvider.System)
    {
        _leaseExpiration = leaseExpiration;
        _logger = logger;
        _leaseDuration = ToUnits(leaseDuration);
        _ownershipCheckInterval = ToUnits(OwnershipCheckInterval);
        _firstRetryDelay = ToUnits(FirstRetryDelay);

        // A third of the way through the lease leaves two thirds to retry a renewal that failed.
        _interval = Math.Max(1, _leaseDuration / 3);

        // How long before its end a lease that could not be renewed counts as lost, as for jobs.
        _margin = ToUnits(GetLeaseMargin(leaseDuration));

        // Without lease expiration, renewing only asks whether the delivery is still ours (a revoked Kafka partition), so ask often.
        if (!leaseExpiration && _interval > _ownershipCheckInterval)
            _interval = _ownershipCheckInterval;
    }

    /// <summary>What a renewal returned.</summary>
    internal struct Outcome
    {
        /// <summary>The broker no longer leases the message to this consumer.</summary>
        public bool Lost;

        /// <summary>Why the renewal failed, to be retried after <see cref="RetryIn"/>.</summary>
        public Exception? Error;

        public TimeSpan RetryIn;
    }

    /// <summary>Starts renewing deliveries that were just received.</summary>
    public void Track(IReadOnlyList<MessageDelivery> deliveries)
    {
        long now = Now();
        lock (Sync)
        {
            foreach (var delivery in deliveries)
                TrackLocked(delivery, now, renewNow: false);
        }
    }

    /// <summary>Starts renewing a delivery again; with <paramref name="renewNow"/>, the first renewal is due at once.</summary>
    public void Track(MessageDelivery delivery, bool renewNow)
    {
        long now = Now();
        lock (Sync)
            TrackLocked(delivery, now, renewNow);
    }

    /// <summary>
    /// Whether <paramref name="delivery"/>'s lease is lost. With lease expiration, a delivery past the point where it
    /// counts as lost is marked lost here, before its handler starts, even if the timer that marks it has not run yet,
    /// as when the thread pool is starved.
    /// </summary>
    public bool CheckLeaseLost(MessageDelivery delivery)
    {
        if (delivery.IsLeaseLost)
            return true;

        if (!_leaseExpiration)
            return false;

        long now = Now();
        if (now < delivery.LostAt)
            return false;

        CancellationTokenSource? renewal;
        lock (Sync)
        {
            if (!delivery.Tracked || delivery.LostAt > now)
                return delivery.IsLeaseLost;

            renewal = RemoveLocked(delivery);
        }

        delivery.MarkLeaseLost();
        TryCancel(renewal);
        return true;
    }

    /// <summary>
    /// Stops renewing every delivery <paramref name="receiver"/> still holds and marks it lost, cancelling its handler,
    /// so it is never settled. Called before the receiver is disposed, which releases those messages to another consumer.
    /// </summary>
    public void MarkLost(IMessageReceiver receiver)
    {
        List<MessageDelivery>? lost = null;
        List<CancellationTokenSource>? renewals = null;
        lock (Sync)
        {
            foreach (var delivery in LeasesLocked)
            {
                if (delivery.Receiver == receiver)
                    (lost ??= []).Add(delivery);
            }

            if (lost is null)
                return;

            foreach (var delivery in lost)
            {
                if (RemoveLocked(delivery) is { } cancellation)
                    (renewals ??= []).Add(cancellation);
            }
        }

        foreach (var delivery in lost)
            delivery.MarkLeaseLost();

        if (renewals is not null)
        {
            foreach (var cancellation in renewals)
                TryCancel(cancellation);
        }
    }

    /// <summary>
    /// Cancels the handler of every delivery it tracks, after the processor cancelled its abort token: a delivery
    /// whose handler is attached later sees that token cancelled (<see cref="MessageDelivery.AttachHandler"/>).
    /// </summary>
    public void CancelHandlers()
    {
        List<MessageDelivery> deliveries;
        lock (Sync)
            deliveries = [.. LeasesLocked];

        foreach (var delivery in deliveries)
            delivery.CancelHandler();
    }

    protected override async Task<Outcome> RenewCoreAsync(MessageDelivery delivery, CancellationToken cancellationToken)
    {
        try
        {
            await delivery.Receiver.RenewAsync(delivery.Message, cancellationToken).AnyContext();
            return default;
        }
        catch (Exception ex) when (ex is MessageLeaseLostException or ObjectDisposedException)
        {
            // A disposed receiver or transport has released the message, so it may already be with another consumer.
            return new Outcome { Lost = true };
        }
        catch (Exception ex)
        {
            return new Outcome { Error = ex };
        }
    }

    protected override bool OnRenewedLocked(MessageDelivery delivery, ref Outcome outcome, long started, long now)
    {
        if (outcome.Lost)
            return false;

        if (outcome.Error is null)
        {
            SetLease(delivery, GetLeaseEnd(delivery, started + _leaseDuration), started);
            delivery.RenewalFailures = 0;
            delivery.RenewAt = now + GetRenewInterval(delivery, now);
            return true;
        }

        long retryIn = GetRetryDelay(++delivery.RenewalFailures, delivery.LeaseExpiresAt - now);
        outcome.RetryIn = ToTimeSpan(retryIn);
        delivery.RenewAt = now + retryIn;
        return true;
    }

    protected override void OnRenewed(MessageDelivery delivery, in Outcome outcome)
    {
        if (outcome.Lost)
            delivery.MarkLeaseLost();
        else if (outcome.Error is not null)
            _logger.LogWarning(outcome.Error, "Could not renew the lease on message {MessageId}; retrying in {Delay}", delivery.Message.MessageId, outcome.RetryIn);
    }

    protected override void OnLeaseExpired(MessageDelivery delivery)
    {
        _logger.LogWarning("Could not renew the lease on message {MessageId} before it ran out; cancelling its handler, and another consumer may receive it",
            delivery.Message.MessageId);
        delivery.MarkLeaseLost();
    }

    private void TrackLocked(MessageDelivery delivery, long now, bool renewNow)
    {
        if (IsDisposedLocked || delivery.Tracked || delivery.IsLeaseLost)
            return;

        if (!renewNow)
            SetLease(delivery, GetLeaseEnd(delivery, now + _leaseDuration), now);

        delivery.RenewAt = renewNow ? now : now + GetRenewInterval(delivery, now);
        delivery.RenewalFailures = 0;
        TrackLocked(delivery, now);
    }

    /// <summary>The broker's own lease end when the transport reports it; otherwise <paramref name="requested"/>.</summary>
    private static long GetLeaseEnd(MessageDelivery delivery, long requested) => delivery.Message.LeaseExpiresAt?.UtcTicks ?? requested;

    /// <summary>
    /// Records the end of a lease the broker granted at <paramref name="grantedAt"/> or later, and when it counts as lost
    /// without a renewal: <see cref="_margin"/> before its end, and at most a quarter of its length.
    /// </summary>
    private void SetLease(MessageDelivery delivery, long expiresAt, long grantedAt)
    {
        long length = Math.Max(0, expiresAt - grantedAt);
        delivery.LeaseExpiresAt = expiresAt;
        delivery.LostAt = expiresAt - Math.Min(_margin, length / 4);
    }

    /// <summary>
    /// A third of the requested lease or, when the broker decides the lease, a third of what is left of it, never less
    /// than <see cref="FirstRetryDelay"/>. Without lease expiration, at most <see cref="OwnershipCheckInterval"/>.
    /// </summary>
    private long GetRenewInterval(MessageDelivery delivery, long now)
    {
        if (delivery.Message.LeaseExpiresAt is null)
            return _interval;

        long interval = (delivery.LeaseExpiresAt - now) / 3;
        if (!_leaseExpiration && interval > _ownershipCheckInterval)
            interval = _ownershipCheckInterval;

        return interval < _firstRetryDelay ? _firstRetryDelay : interval;
    }

    /// <summary>Backs off from <see cref="FirstRetryDelay"/>, at most to the renewal interval, and to half of what is left of the lease.</summary>
    private long GetRetryDelay(int failures, long remaining)
    {
        long delay = Math.Min(_firstRetryDelay * (1L << Math.Min(failures - 1, 20)), _interval);
        if (remaining > 0 && delay > remaining / 2)
            delay = remaining / 2;

        return delay < _firstRetryDelay ? _firstRetryDelay : delay;
    }
}
