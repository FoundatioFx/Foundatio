using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging.Outbox;

/// <summary>
/// Stores messages in the application's unit of work, such as a DbContext's change tracker or an open transaction, so
/// they commit or roll back with it. An outbox implementation passes one to <see cref="IOutboxStaging.CreateClient"/>.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface IOutboxWriter
{
    /// <summary>Stores <paramref name="messages"/>, which a send or publish produced, in the unit of work.</summary>
    ValueTask WriteAsync(IReadOnlyList<StagedMessage> messages, CancellationToken cancellationToken = default);
}

/// <summary>
/// What an outbox implementation needs from Foundatio to stage messages: the <see cref="IMessageClient"/> of a unit of
/// work, and a way to wake the dispatcher after a commit. Registered by <see cref="FoundatioMessagingBuilder.UseOutbox"/>.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface IOutboxStaging
{
    /// <summary>
    /// Returns a client whose sends and publishes are validated, routed and serialized as <see cref="IMessageClient"/>'s
    /// are, through the application's <see cref="FoundatioMessagingBuilder.DecorateClient"/> decorators, and then given
    /// to <paramref name="writer"/> instead of the transport. Its <see cref="IMessageClient.SubscribeAsync{T}"/> throws
    /// <see cref="System.NotSupportedException"/>. The client is cheap; create one per unit of work.
    /// </summary>
    /// <param name="writer">Stores what the client's sends and publishes produce.</param>
    /// <param name="services">
    /// The service provider the outbox was resolved from: the app's <see cref="IOutgoingMiddleware"/> runs in its scope,
    /// as it does for an <see cref="IMessageClient"/> resolved from it. Null, or the root provider, runs it in the scope
    /// of the message handler or job making the call, or in a new one.
    /// </param>
    IMessageClient CreateClient(IOutboxWriter writer, System.IServiceProvider? services = null);

    /// <summary>
    /// Wakes this process's dispatcher after a transaction that stored messages committed, so it sends them now instead
    /// of at its next poll. Cheap and safe to call too often: a wake-up that finds nothing claims nothing.
    /// </summary>
    void NotifyCommitted();
}
