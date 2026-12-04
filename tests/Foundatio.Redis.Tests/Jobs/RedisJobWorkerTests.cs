using System;
using Foundatio.Jobs.Store;
using Foundatio.Tests.Jobs;
using Xunit;

namespace Foundatio.Redis.Tests.Jobs;

/// <summary>Runs job workers and the CRON scheduler on the Redis store, each test under a key prefix of its own.</summary>
public class RedisJobWorkerTests(ITestOutputHelper output) : JobWorkerTestsBase(output)
{
    protected override IJobStore CreateStore()
    {
        var muxer = SharedConnection.GetMuxer(Log);
        Assert.SkipWhen(muxer is null, "RedisConnectionString is not configured.");
        return new RedisJobStore(muxer, new RedisJobStoreOptions { Prefix = $"foundatio-tests:workers-{Guid.NewGuid():N}" });
    }
}
