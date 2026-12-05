using System;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace Foundatio.Messaging;

/// <summary>
/// Chooses a message transport: what <see cref="FoundatioMessagingBuilder"/> offers for its queues and topics, and all
/// that <see cref="FoundatioMessagingBuilder.ForTopics"/> offers for the topics' own transport. A provider's
/// <c>Use*</c> helper extends it, so it works in both places and returns the builder it was called on.
/// </summary>
/// <example>
/// <code>
/// public static TBuilder UseMyBroker&lt;TBuilder&gt;(this TBuilder builder, string connectionString) where TBuilder : IMessagingTransportBuilder
/// {
///     builder.UseTransport(sp => new MyBrokerTransport(connectionString));
///     return builder;
/// }
/// </code>
/// </example>
public interface IMessagingTransportBuilder
{
    /// <summary>The service collection being configured, for provider extensions that register their own services.</summary>
    IServiceCollection Services { get; }

    /// <summary>Uses a process-local transport, on <see cref="MessagingOptions.TimeProvider"/>. Messages are lost when the process stops.</summary>
    IMessagingTransportBuilder UseInMemory();

    /// <summary>Uses a transport you create and dispose yourself, for example one shared by several hosts in a test.</summary>
    /// <remarks>Ignored when <c>AddFoundatioTestHarness()</c> is registered, before or after this call: the harness owns the transport.</remarks>
    IMessagingTransportBuilder UseTransport(IMessageTransport transport);

    /// <summary>Uses a transport created, and disposed, by the service provider.</summary>
    /// <remarks>Ignored when <c>AddFoundatioTestHarness()</c> is registered, before or after this call: the harness owns the transport.</remarks>
    IMessagingTransportBuilder UseTransport(Func<IServiceProvider, IMessageTransport> factory);
}
