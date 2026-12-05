using Microsoft.Extensions.Logging;

namespace Foundatio.Jobs.Store;

/// <summary>Settings for <see cref="RedisJobStore"/>.</summary>
public sealed record RedisJobStoreOptions
{
    /// <summary>
    /// The StackExchange.Redis configuration string to connect with, for example "localhost:6379", when the store is
    /// registered with <c>UseRedis(options)</c> or an options factory. Each service provider connects once per string,
    /// shared with messaging and other <c>UseRedis</c> calls given the same one, and disposes the connection. Null uses
    /// the <see cref="StackExchange.Redis.IConnectionMultiplexer"/> registered in the service collection; ignored when a
    /// connection or connection string is passed to <c>UseRedis</c> itself.
    /// </summary>
    public string? ConnectionString { get; init; }

    /// <summary>Prepended to every key and used as the store's hash tag, so the whole store lives on one cluster slot.</summary>
    public string Prefix { get; init; } = "foundatio:jobs";

    /// <summary>The Redis database to use, or -1 for the connection's default.</summary>
    public int Database { get; init; } = -1;

    /// <summary>
    /// Receives the store's logs, such as the warning on first use when Redis can evict job keys. Null for no logging;
    /// <c>UseRedis</c> on the jobs builder takes the app's when it is unset.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}
