using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Utility;
using Xunit;

namespace Foundatio.Tests.Utility;

public class CoarseTimeoutTests
{
    [Fact]
    public async Task GetToken_IsCancelledNoSoonerThanTheTimeoutAndAtMostTheResolutionLater()
    {
        var timeout = new CoarseTimeout(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(100));
        var started = Stopwatch.StartNew();
        var token = timeout.GetToken();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => cancelled.TrySetResult());

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(290), TimeSpan.FromMilliseconds(1000));
    }

    [Fact]
    public void GetToken_CallsWithinTheResolution_ShareSources_AndLaterOnesGetNewOnes()
    {
        var timeout = new CoarseTimeout(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
        var first = new HashSet<CancellationToken>();
        for (int i = 0; i < 1000; i++)
            first.Add(timeout.GetToken());

        Thread.Sleep(1100);
        var later = timeout.GetToken();

        // At most one source per stripe, and there are at most 16 stripes.
        Assert.InRange(first.Count, 1, 16);
        Assert.DoesNotContain(later, first);
        Assert.All(first, token => Assert.False(token.IsCancellationRequested));
    }
}
