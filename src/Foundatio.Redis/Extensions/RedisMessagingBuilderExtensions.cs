using System;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="RedisMessageTransport"/> as the transport for Foundatio messaging.</summary>
public static class RedisMessagingBuilderExtensions
{
    /// <summary>
    /// Uses Redis Streams as the message transport, connecting with <paramref name="connectionString"/>. The connection
    /// is registered as the service collection's <see cref="IConnectionMultiplexer"/>, so jobs (<c>UseRedis</c> on the
    /// jobs builder with the same string), caches and locks can share it, and the service provider disposes it. Redis
    /// being down at startup does not fail it unless the string sets <c>abortConnect=true</c>.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="connectionString">The StackExchange.Redis configuration string, for example "localhost:6379".</param>
    /// <param name="options">
    /// The transport's options; its connection string is not used. A <see cref="RedisMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="RedisMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// An <see cref="IConnectionMultiplexer"/> is registered already, other than by a <c>UseRedis</c> call with the same connection string.
    /// </exception>
    public static TBuilder UseRedis<TBuilder>(this TBuilder builder, string connectionString, RedisMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        RedisConnectionRegistration.Add(builder.Services, connectionString);
        builder.UseTransport(sp => Create(sp, sp.GetRequiredService<IConnectionMultiplexer>(), options ?? new RedisMessageTransportOptions()));
        return builder;
    }

    /// <summary>
    /// Uses Redis Streams as the message transport, connecting with the options' <see cref="RedisMessageTransportOptions.ConnectionString"/>,
    /// or on the <see cref="IConnectionMultiplexer"/> registered in the service collection when it is null. The service
    /// provider creates and disposes the transport, and a connection it made; a registered one stays yours.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">
    /// The transport's options. A <see cref="RedisMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="RedisMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    /// <exception cref="InvalidOperationException">The options have no connection string and no <see cref="IConnectionMultiplexer"/> is registered when the transport is created.</exception>
    public static TBuilder UseRedis<TBuilder>(this TBuilder builder, RedisMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        options ??= new RedisMessageTransportOptions();
        RedisConnectionRegistration.AddConnections(builder.Services);
        builder.UseTransport(sp => Create(sp, RedisConnectionRegistration.Resolve(sp, options.ConnectionString, "AddFoundatioMessaging"), options));
        return builder;
    }

    /// <summary>
    /// Uses Redis Streams as the message transport, with options built from the service provider, for example from
    /// configuration, connecting as <see cref="UseRedis{TBuilder}(TBuilder, RedisMessageTransportOptions?)"/> does.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">
    /// Builds the transport's options. A <see cref="RedisMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="RedisMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    /// <exception cref="InvalidOperationException">The options have no connection string and no <see cref="IConnectionMultiplexer"/> is registered when the transport is created.</exception>
    public static TBuilder UseRedis<TBuilder>(this TBuilder builder, Func<IServiceProvider, RedisMessageTransportOptions> options) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        RedisConnectionRegistration.AddConnections(builder.Services);
        builder.UseTransport(sp =>
        {
            var created = options(sp) ?? throw new InvalidOperationException("The options factory passed to UseRedis returned null.");
            return Create(sp, RedisConnectionRegistration.Resolve(sp, created.ConnectionString, "AddFoundatioMessaging"), created);
        });
        return builder;
    }

    /// <summary>
    /// Uses Redis Streams as the message transport, on <paramref name="connection"/>. The service provider creates
    /// and disposes the transport; the connection stays yours.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="connection">The connection to use.</param>
    /// <param name="options">
    /// The transport's options. A <see cref="RedisMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="RedisMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    public static TBuilder UseRedis<TBuilder>(this TBuilder builder, IConnectionMultiplexer connection, RedisMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connection);
        builder.UseTransport(sp => Create(sp, connection, options ?? new RedisMessageTransportOptions()));
        return builder;
    }

    private static RedisMessageTransport Create(IServiceProvider services, IConnectionMultiplexer connection, RedisMessageTransportOptions options)
    {
        return new RedisMessageTransport(connection, options with
        {
            LoggerFactory = options.LoggerFactory ?? services.GetService<ILoggerFactory>(),
            TimeProvider = options.TimeProvider ?? MessagingOptions.ResolveTimeProvider(services)
        });
    }
}
