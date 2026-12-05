using System;

namespace Foundatio.EntityFrameworkCore;

/// <summary>
/// A row of the outbox table that <c>modelBuilder.AddFoundatioOutbox()</c> maps: a message sent or published, or a job
/// enqueued, in an <see cref="Foundatio.Messaging.IOutbox.Begin"/> scope, stored in the application's transaction and
/// deleted once it is sent or the job is created.
/// </summary>
/// <remarks>
/// Query it like any entity to inspect what is waiting. A parked message (<see cref="ParkedAt"/> set) can never be
/// sent as it is; delete it, or set <see cref="ParkedAt"/> and <see cref="AvailableAt"/> to null to send it again
/// after fixing the cause. Don't change the other columns: the message is sent as it was staged.
/// </remarks>
public class OutboxMessage
{
    /// <summary>The message id, sent unchanged every time the message is dispatched.</summary>
    public string Id { get; set; } = null!;

    /// <summary>Where it goes: <c>queue:name</c> for a send, <c>topic:name</c> for a publish, <c>job:name</c> for a job enqueue.</summary>
    public string Destination { get; set; } = null!;

    /// <summary>The message type's name, or the job's.</summary>
    public string MessageType { get; set; } = null!;

    /// <summary>The serialized message, or the job's serialized arguments.</summary>
    public byte[] Body { get; set; } = null!;

    /// <summary>The headers to send, as a JSON object.</summary>
    public string Headers { get; set; } = null!;

    /// <summary>Not delivered, or the job not run, before this time (UTC).</summary>
    public DateTime? DeliverAt { get; set; }

    /// <summary>Dropped instead of sent after this time (UTC), when the message has a time to live.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>The message's group key, or the job's concurrency key.</summary>
    public string? GroupKey { get; set; }

    /// <summary>The message's deduplication id, or the job's deduplication key.</summary>
    public string? DeduplicationId { get; set; }

    /// <summary>When it was sent through the outbox (UTC), on the application's clock.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>How many times a dispatcher has claimed it.</summary>
    public int Attempts { get; set; }

    /// <summary>
    /// When it may be claimed next, on the database's clock (UTC): null when committed and never claimed; the end of
    /// a dispatcher's claim while it is being sent; the time of the next try after a failed send.
    /// </summary>
    public DateTime? AvailableAt { get; set; }

    /// <summary>When it was parked because it can never be sent (UTC), or null.</summary>
    public DateTime? ParkedAt { get; set; }

    /// <summary>The last error sending it.</summary>
    public string? LastError { get; set; }
}
