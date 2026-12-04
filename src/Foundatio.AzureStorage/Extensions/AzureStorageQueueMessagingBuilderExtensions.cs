using System;
using Azure.Storage.Queues;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="AzureStorageQueueMessageTransport"/> as the messaging transport.</summary>
public static class AzureStorageQueueMessagingBuilderExtensions
{
    /// <summary>Uses Azure Storage Queues through the storage account's connection string, for example <c>UseDevelopmentStorage=true</c> for Azurite.</summary>
    public static TBuilder UseAzureStorageQueues<TBuilder>(this TBuilder builder, string connectionString, AzureStorageQueueMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseAzureStorageQueues((options ?? new AzureStorageQueueMessageTransportOptions()) with { ConnectionString = connectionString });
    }

    /// <summary>
    /// Uses Azure Storage Queues with <paramref name="options"/>. Without a connection string or service URI in them,
    /// uses the <see cref="QueueServiceClient"/> registered in the service collection.
    /// </summary>
    public static TBuilder UseAzureStorageQueues<TBuilder>(this TBuilder builder, AzureStorageQueueMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseTransport(sp => Create(sp, options ?? new AzureStorageQueueMessageTransportOptions()));
        return builder;
    }

    /// <summary>Uses Azure Storage Queues with options built from the service provider, for example from configuration.</summary>
    public static TBuilder UseAzureStorageQueues<TBuilder>(this TBuilder builder, Func<IServiceProvider, AzureStorageQueueMessageTransportOptions> options) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.UseTransport(sp => Create(sp, options(sp)));
        return builder;
    }

    /// <summary>
    /// Uses Azure Storage Queues through <paramref name="service"/>, which the app owns. Its clients must not
    /// base64-encode messages (<see cref="QueueMessageEncoding.None"/>, the default).
    /// </summary>
    public static TBuilder UseAzureStorageQueues<TBuilder>(this TBuilder builder, QueueServiceClient service, AzureStorageQueueMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(service);
        builder.UseTransport(sp => new AzureStorageQueueMessageTransport(service, WithServices(sp, options ?? new AzureStorageQueueMessageTransportOptions())));
        return builder;
    }

    private static AzureStorageQueueMessageTransport Create(IServiceProvider services, AzureStorageQueueMessageTransportOptions? options)
    {
        if (options is null)
            throw new InvalidOperationException("The options factory passed to UseAzureStorageQueues returned null.");

        options = WithServices(services, options);
        if (!String.IsNullOrEmpty(options.ConnectionString) || options.ServiceUri is not null)
            return new AzureStorageQueueMessageTransport(options);

        var service = services.GetService<QueueServiceClient>()
            ?? throw new InvalidOperationException("UseAzureStorageQueues() inside AddFoundatioMessaging needs a connection: set ConnectionString, or ServiceUri with a Credential, " +
                "in its options, pass one to UseAzureStorageQueues(connectionString), or register a QueueServiceClient in the service collection.");

        return new AzureStorageQueueMessageTransport(service, options);
    }

    private static AzureStorageQueueMessageTransportOptions WithServices(IServiceProvider services, AzureStorageQueueMessageTransportOptions options) => options with
    {
        LoggerFactory = options.LoggerFactory ?? services.GetService<ILoggerFactory>(),
        TimeProvider = options.TimeProvider ?? MessagingOptions.ResolveTimeProvider(services)
    };
}
