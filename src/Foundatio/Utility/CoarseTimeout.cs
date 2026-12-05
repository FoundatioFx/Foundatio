using System;
using System.Threading;

namespace Foundatio.Utility;

/// <summary>
/// Gives out tokens that are cancelled no sooner than a timeout after they were taken, and at most a resolution later,
/// so calls that start within one resolution of each other share one timer instead of each arming its own. For
/// timeouts that rarely fire on calls that are frequent, such as settlements. Tokens are striped by processor, so
/// concurrent calls don't all register on one source.
/// </summary>
internal sealed class CoarseTimeout
{
    private readonly TimeSpan _timeout;
    private readonly long _resolutionMs;
    private readonly Stripe[] _stripes;
    private readonly int _mask;

    public CoarseTimeout(TimeSpan timeout, TimeSpan resolution)
    {
        _timeout = timeout + resolution;
        _resolutionMs = Math.Max(1, (long)resolution.TotalMilliseconds);
        int stripes = 1;
        while (stripes < Environment.ProcessorCount && stripes < 16)
            stripes <<= 1;

        _stripes = new Stripe[stripes];
        for (int i = 0; i < stripes; i++)
            _stripes[i] = new Stripe();

        _mask = stripes - 1;
    }

    /// <summary>A token cancelled between the timeout and the timeout plus the resolution from now.</summary>
    public CancellationToken GetToken()
    {
        var stripe = _stripes[Thread.GetCurrentProcessorId() & _mask];
        long now = Environment.TickCount64;
        var current = Volatile.Read(ref stripe.Current);
        return current is not null && now < current.Until ? current.Token : Renew(stripe, now);
    }

    private CancellationToken Renew(Stripe stripe, long now)
    {
        lock (stripe)
        {
            var current = stripe.Current;
            if (current is not null && now < current.Until)
                return current.Token;

            // Never disposed: once its timer has fired the source holds nothing, and calls may still hold its token.
            var bucket = new Bucket(new CancellationTokenSource(_timeout).Token, now + _resolutionMs);
            Volatile.Write(ref stripe.Current, bucket);
            return bucket.Token;
        }
    }

    private sealed class Stripe
    {
        public Bucket? Current;
    }

    private sealed record Bucket(CancellationToken Token, long Until);
}
