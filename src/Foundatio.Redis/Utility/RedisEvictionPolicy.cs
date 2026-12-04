using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Foundatio.Extensions;
using StackExchange.Redis;

namespace Foundatio.Redis.Utility;

/// <summary>The <c>maxmemory-policy</c> of one Redis primary, and whether it has a <c>maxmemory</c> limit to apply it at.</summary>
internal readonly record struct RedisEvictionPolicy(EndPoint Server, string Policy, bool HasLimit)
{
    /// <summary>Whether the server evicts keys when full, including keys without a TTL: an <c>allkeys-*</c> policy with a limit.</summary>
    public bool EvictsAnyKey => HasLimit && Policy.StartsWith("allkeys-", System.StringComparison.Ordinal);

    /// <summary>Whether the server evicts some keys when full: any policy but <c>noeviction</c>, with a limit.</summary>
    public bool EvictsSomeKeys => HasLimit && Policy != "noeviction";

    /// <summary>
    /// Reads <c>INFO memory</c> from each connected primary of <paramref name="connection"/>. Empty when none is
    /// connected yet, or none reports a policy, as some Redis-compatible servers don't.
    /// </summary>
    public static async Task<IReadOnlyList<RedisEvictionPolicy>> ReadAsync(IConnectionMultiplexer connection)
    {
        var policies = new List<RedisEvictionPolicy>();
        foreach (var server in connection.GetServers().Where(s => s.IsConnected && !s.IsReplica))
        {
            string? policy = null, maxMemory = null;
            foreach (var (name, value) in (await server.InfoAsync("memory").AnyContext()).SelectMany(g => g))
            {
                if (name == "maxmemory_policy")
                    policy = value;
                else if (name == "maxmemory")
                    maxMemory = value;
            }

            if (policy is not null)
                policies.Add(new RedisEvictionPolicy(server.EndPoint, policy, maxMemory is not null and not "0"));
        }

        return policies;
    }
}
