using System;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Messaging;

/// <summary>
/// The transport <see cref="FoundatioMessagingBuilder.ForTopics"/> chose. One the service provider created is disposed
/// with it; one registered as an instance is not, since the provider never disposes instances.
/// </summary>
/// <remarks>
/// An error disposing the transport is logged, not thrown: the service provider stops disposing at the first error, and
/// this is disposed before the queues' transport, which would stay open.
/// </remarks>
internal sealed class TopicTransportRegistration(IMessageTransport transport, ILogger? logger = null) : IAsyncDisposable, IDisposable
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public IMessageTransport Transport { get; } = transport;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Transport.DisposeAsync().AnyContext();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing the topics' message transport");
        }
    }

    public void Dispose()
    {
        try
        {
            if (Transport is IDisposable disposable)
                disposable.Dispose();
            else
                Transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing the topics' message transport");
        }
    }
}
