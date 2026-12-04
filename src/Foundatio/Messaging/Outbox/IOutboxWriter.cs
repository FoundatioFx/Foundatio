using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging.Outbox;

/// <summary>
/// Stores messages and job enqueues in the application's unit of work, such as a DbContext's change tracker or an open
/// transaction, so they commit or roll back with it. An outbox implementation returns one from its
/// <see cref="TransactionalScope.Writer"/>.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface IOutboxWriter
{
    /// <summary>Stores <paramref name="messages"/>, which a send, publish or job enqueue produced, in the unit of work.</summary>
    ValueTask WriteAsync(IReadOnlyList<StagedMessage> messages, CancellationToken cancellationToken = default);
}

/// <summary>
/// What an outbox implementation needs from Foundatio besides its <see cref="TransactionalScope"/>: a way to wake the
/// dispatcher after a commit. Registered by <see cref="FoundatioMessagingBuilder.UseOutbox"/>.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface IOutboxStaging
{
    /// <summary>
    /// Wakes this process's dispatcher after a transaction that stored messages committed, so it sends them now instead
    /// of at its next poll. Cheap and safe to call too often: a wake-up that finds nothing claims nothing.
    /// </summary>
    void NotifyCommitted();
}
