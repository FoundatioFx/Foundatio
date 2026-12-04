using System;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="RedisJobStore"/> as the store for Foundatio jobs.</summary>
public static class RedisJobsBuilderExtensions
{
    /// <summary>
    /// Stores jobs in Redis, connecting with <paramref name="connectionString"/>, so every instance shares them. The
    /// connection is registered as the service collection's <see cref="IConnectionMultiplexer"/>, so messaging
    /// (<c>UseRedis</c> on the messaging builder with the same string), caches and locks can share it, and the service
    /// provider disposes it. Redis being down at startup does not fail it unless the string sets <c>abortConnect=true</c>.
    /// </summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="connectionString">The StackExchange.Redis configuration string, for example "localhost:6379".</param>
    /// <param name="options">The store's options.</param>
    /// <exception cref="InvalidOperationException">
    /// An <see cref="IConnectionMultiplexer"/> is registered already, other than by a <c>UseRedis</c> call with the same connection string.
    /// </exception>
    public static FoundatioJobsBuilder UseRedis(this FoundatioJobsBuilder builder, string connectionString, RedisJobStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        RedisConnectionRegistration.Add(builder.Services, connectionString);
        return builder.UseRedis(options);
    }

    /// <summary>
    /// Stores jobs in Redis, on the <see cref="IConnectionMultiplexer"/> registered in the service collection, so
    /// every instance shares them. The connection stays yours.
    /// </summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="options">The store's options.</param>
    /// <exception cref="InvalidOperationException">No <see cref="IConnectionMultiplexer"/> is registered when the store is created.</exception>
    public static FoundatioJobsBuilder UseRedis(this FoundatioJobsBuilder builder, RedisJobStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseStore(sp => Create(sp, GetConnection(sp), options ?? new RedisJobStoreOptions()));
    }

    /// <summary>
    /// Stores jobs in Redis, on the <see cref="IConnectionMultiplexer"/> registered in the service collection, with
    /// options built from the service provider, for example from configuration. The connection stays yours.
    /// </summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="options">Builds the store's options.</param>
    /// <exception cref="InvalidOperationException">No <see cref="IConnectionMultiplexer"/> is registered when the store is created.</exception>
    public static FoundatioJobsBuilder UseRedis(this FoundatioJobsBuilder builder, Func<IServiceProvider, RedisJobStoreOptions> options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return builder.UseStore(sp => Create(sp, GetConnection(sp), options(sp)));
    }

    /// <summary>Stores jobs in Redis, on <paramref name="connection"/>, so every instance shares them. The connection stays yours.</summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="connection">The connection to use.</param>
    /// <param name="options">The store's options.</param>
    public static FoundatioJobsBuilder UseRedis(this FoundatioJobsBuilder builder, IConnectionMultiplexer connection, RedisJobStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connection);
        return builder.UseStore(sp => Create(sp, connection, options ?? new RedisJobStoreOptions()));
    }

    private static RedisJobStore Create(IServiceProvider services, IConnectionMultiplexer connection, RedisJobStoreOptions? options)
    {
        if (options is null)
            throw new InvalidOperationException("The options factory passed to UseRedis returned null.");

        return new RedisJobStore(connection, options with { LoggerFactory = options.LoggerFactory ?? services.GetService<ILoggerFactory>() });
    }

    private static IConnectionMultiplexer GetConnection(IServiceProvider services)
    {
        return services.GetService<IConnectionMultiplexer>()
            ?? throw new InvalidOperationException("UseRedis() inside AddFoundatioJobs needs an IConnectionMultiplexer. Register one, for example services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(\"localhost\")), or pass one to UseRedis(connection).");
    }
}
