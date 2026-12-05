using System;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="KafkaMessageTransport"/> as the transport for Foundatio messaging.</summary>
public static class KafkaMessagingBuilderExtensions
{
    /// <summary>
    /// Uses Kafka as the message transport, with the default options. The service provider creates and disposes the
    /// transport.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="bootstrapServers">The brokers to connect to, for example "localhost:9092".</param>
    /// <param name="options">The transport's other options; <paramref name="bootstrapServers"/> replaces their BootstrapServers. Logger and clock are filled as for the options overload.</param>
    public static TBuilder UseKafka<TBuilder>(this TBuilder builder, string bootstrapServers, KafkaMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bootstrapServers);
        return builder.UseKafka(options is null ? new KafkaMessageTransportOptions { BootstrapServers = bootstrapServers } : options with { BootstrapServers = bootstrapServers });
    }

    /// <summary>Uses Kafka as the message transport. The service provider creates and disposes the transport.</summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">
    /// The transport's options. A <see cref="KafkaMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="KafkaMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    public static TBuilder UseKafka<TBuilder>(this TBuilder builder, KafkaMessageTransportOptions options) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.UseTransport(sp => Create(sp, options));
        return builder;
    }

    /// <summary>
    /// Uses Kafka as the message transport, with options built from the service provider, for example from
    /// configuration. The service provider creates and disposes the transport.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">
    /// Builds the transport's options. A <see cref="KafkaMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="KafkaMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    public static TBuilder UseKafka<TBuilder>(this TBuilder builder, Func<IServiceProvider, KafkaMessageTransportOptions> options) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.UseTransport(sp => Create(sp, options(sp)));
        return builder;
    }

    private static KafkaMessageTransport Create(IServiceProvider services, KafkaMessageTransportOptions? options)
    {
        if (options is null)
            throw new InvalidOperationException("The options factory passed to UseKafka returned null.");

        return new KafkaMessageTransport(options with
        {
            LoggerFactory = options.LoggerFactory ?? services.GetService<ILoggerFactory>(),
            TimeProvider = options.TimeProvider ?? MessagingOptions.ResolveTimeProvider(services)
        });
    }
}
