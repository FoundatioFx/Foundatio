using System;
using Foundatio.Messaging.Transport;
using Foundatio.Testing;
using Foundatio.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging;

/// <summary>What <see cref="FoundatioMessagingBuilder.ForTopics"/> hands its callback: it only chooses the topics' transport.</summary>
internal sealed class TopicTransportBuilder(IServiceCollection services) : IMessagingTransportBuilder
{
    public IServiceCollection Services { get; } = services;

    public bool TransportChosen { get; private set; }

    public IMessagingTransportBuilder UseInMemory()
        => UseTransport(sp => new InMemoryMessageTransport(MessagingOptions.ResolveTimeProvider(sp)));

    public IMessagingTransportBuilder UseTransport(IMessageTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        TransportChosen = true;
        if (TestHarnessRegistration.IsRegistered(Services))
            return this;

        Services.RemoveAll<TopicTransportRegistration>();
        Services.AddSingleton(new TopicTransportRegistration(transport));
        return this;
    }

    public IMessagingTransportBuilder UseTransport(Func<IServiceProvider, IMessageTransport> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        TransportChosen = true;
        if (TestHarnessRegistration.IsRegistered(Services))
            return this;

        // Created by the service provider, so the provider disposes it, and with it the transport.
        Services.ReplaceSingleton(sp => new TopicTransportRegistration(factory(sp), sp.GetService<ILoggerFactory>()?.CreateLogger<TopicTransportRegistration>()));
        return this;
    }
}
