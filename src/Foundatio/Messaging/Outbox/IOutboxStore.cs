using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Messaging.Outbox;

/// <summary>
/// Where a transactional outbox keeps its messages between the commit that stored them and their dispatch. Foundatio's
/// dispatcher claims due messages, sends them, then completes, retries or parks each one.
/// </summary>
/// <remarks>
/// <para>
/// Storing is the implementation's own business, since it has to happen in the application's transaction: an
/// implementation gives the application an <see cref="IMessageClient"/> from <see cref="IOutboxStaging.CreateClient"/>
/// with an <see cref="IOutboxWriter"/> that adds each <see cref="StagedMessage"/> to that transaction. Only committed
/// messages may be claimed.
/// </para>
/// <para>
/// Times that decide what is due (leases and retry delays) are relative, so the store can judge them on one clock
/// shared by every process, such as the database's. All members must be safe to call concurrently, from several
/// processes. Implementations are verified by <c>OutboxTestsBase</c> in Foundatio.TestHarness.
/// </para>
/// </remarks>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface IOutboxStore
{
    /// <summary>
    /// Claims up to <paramref name="maxCount"/> committed messages that are due, oldest first where the store can tell,
    /// and hides them from other claims for <paramref name="lease"/>; increments each one's <see cref="StagedMessage.Attempts"/>.
    /// Messages another claim holds, retries waiting out their delay, and parked messages are not due. A message whose
    /// lease ended without being completed, retried or parked, because its dispatcher crashed, is due again.
    /// </summary>
    Task<IReadOnlyList<StagedMessage>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken = default);

    /// <summary>Removes sent messages. Ids that no longer exist are ignored.</summary>
    Task CompleteAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);

    /// <summary>Releases a claimed message that could not be sent, due again after <paramref name="delay"/>, and records <paramref name="error"/>.</summary>
    Task RetryAsync(string id, TimeSpan delay, string error, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps a message that can never be sent, such as one the transport rejects as too large, without claiming it
    /// again, and records <paramref name="error"/>. Parked messages stay until the application deletes or releases them.
    /// </summary>
    Task ParkAsync(string id, string error, CancellationToken cancellationToken = default);

    /// <summary>Counts the pending and parked messages. Keep it cheap: metrics and health checks call it every few seconds.</summary>
    Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken = default);
}
