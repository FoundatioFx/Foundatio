namespace Foundatio.Messaging.Outbox;

/// <summary>Wakes the outbox's dispatcher after a commit.</summary>
internal sealed class OutboxStaging(OutboxDispatcher dispatcher) : IOutboxStaging
{
    public void NotifyCommitted() => dispatcher.Signal();
}
