using System;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="RabbitMQMessageTransport"/> as the transport for Foundatio messaging.</summary>
public static class RabbitMQMessagingBuilderExtensions
{
    /// <summary>
    /// Uses RabbitMQ as the message transport, connecting to <paramref name="connectionString"/> with the default
    /// options. The service provider creates and disposes the transport and its connections.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="connectionString">An <c>amqp://</c> or <c>amqps://</c> URI, for example "amqp://guest:guest@localhost:5672".</param>
    /// <param name="options">The transport's other options; <paramref name="connectionString"/> replaces their ConnectionString. Logger and clock are filled as for the options overload.</param>
    public static TBuilder UseRabbitMQ<TBuilder>(this TBuilder builder, string connectionString, RabbitMQMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseRabbitMQ((options ?? new RabbitMQMessageTransportOptions()) with { ConnectionString = connectionString });
    }

    /// <summary>
    /// Uses RabbitMQ as the message transport. With a <see cref="RabbitMQMessageTransportOptions.ConnectionString"/>,
    /// the transport opens its own connections; without one, it uses the <see cref="IConnection"/> registered in the
    /// service collection (for example by Aspire's RabbitMQ client integration), which stays the app's. The service
    /// provider creates and disposes the transport.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">
    /// The transport's options. A <see cref="RabbitMQMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="RabbitMQMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    /// <exception cref="InvalidOperationException">There is no connection string and no <see cref="IConnection"/> is registered when the transport is created.</exception>
    public static TBuilder UseRabbitMQ<TBuilder>(this TBuilder builder, RabbitMQMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseTransport(sp => Create(sp, null, options ?? new RabbitMQMessageTransportOptions()));
        return builder;
    }

    /// <summary>
    /// Uses RabbitMQ as the message transport, with options built from the service provider, for example from
    /// configuration. With a <see cref="RabbitMQMessageTransportOptions.ConnectionString"/>, the transport opens its own
    /// connections; without one, it uses the <see cref="IConnection"/> registered in the service collection, which
    /// stays the app's. The service provider creates and disposes the transport.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">
    /// Builds the transport's options. A <see cref="RabbitMQMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="RabbitMQMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    /// <exception cref="InvalidOperationException">There is no connection string and no <see cref="IConnection"/> is registered when the transport is created.</exception>
    public static TBuilder UseRabbitMQ<TBuilder>(this TBuilder builder, Func<IServiceProvider, RabbitMQMessageTransportOptions> options) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.UseTransport(sp => Create(sp, null, options(sp)));
        return builder;
    }

    /// <summary>
    /// Uses RabbitMQ as the message transport, on <paramref name="connection"/>. The service provider creates and
    /// disposes the transport; the connection stays yours.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="connection">The connection to publish and receive on.</param>
    /// <param name="options">
    /// The transport's options; its <see cref="RabbitMQMessageTransportOptions.ConnectionString"/> is only used for the
    /// virtual host and credentials of <see cref="RabbitMQMessageTransportOptions.ManagementEndpoint"/>. A
    /// <see cref="RabbitMQMessageTransportOptions.LoggerFactory"/> or <see cref="RabbitMQMessageTransportOptions.TimeProvider"/>
    /// left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    public static TBuilder UseRabbitMQ<TBuilder>(this TBuilder builder, IConnection connection, RabbitMQMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connection);
        builder.UseTransport(sp => Create(sp, connection, options ?? new RabbitMQMessageTransportOptions()));
        return builder;
    }

    private static RabbitMQMessageTransport Create(IServiceProvider services, IConnection? connection, RabbitMQMessageTransportOptions? options)
    {
        if (options is null)
            throw new InvalidOperationException("The options factory passed to UseRabbitMQ returned null.");

        options = options with
        {
            LoggerFactory = options.LoggerFactory ?? services.GetService<ILoggerFactory>(),
            TimeProvider = options.TimeProvider ?? MessagingOptions.ResolveTimeProvider(services)
        };

        if (connection is not null)
            return new RabbitMQMessageTransport(connection, options);
        if (!String.IsNullOrWhiteSpace(options.ConnectionString))
            return new RabbitMQMessageTransport(options);

        return new RabbitMQMessageTransport(services.GetService<IConnection>()
            ?? throw new InvalidOperationException("UseRabbitMQ() inside AddFoundatioMessaging needs a connection string or an IConnection. Pass one, " +
                "for example UseRabbitMQ(\"amqp://guest:guest@localhost:5672\"), or register an IConnection, for example with Aspire's AddRabbitMQClient."), options);
    }
}
