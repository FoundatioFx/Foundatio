namespace Foundatio.Messaging;

/// <summary>
/// The broker's own names for a queue or durable subscription, for infrastructure that has to refer to them: an
/// autoscaler's queue, an alarm, an access policy, a Terraform resource. A transport may shorten or hash Foundatio's
/// names to fit the broker's rules, so these are the names to use, not the ones Foundatio was given.
/// </summary>
public sealed record MessageSourceAddress
{
    /// <summary>The queue or durable subscription.</summary>
    public required MessageSource Source { get; init; }

    /// <summary>What the source's messages are received from: on SQS, the queue (a durable subscription's own queue).</summary>
    public required BrokerEntityAddress Queue { get; init; }

    /// <summary>Where its dead letters are kept, or null when the broker keeps them inside <see cref="Queue"/>.</summary>
    public BrokerEntityAddress? DeadLetterQueue { get; init; }

    /// <summary>The topic a durable subscription copies messages from; null for a queue.</summary>
    public BrokerEntityAddress? Topic { get; init; }
}

/// <summary>One queue or topic as the broker names it.</summary>
/// <param name="Name">The broker's name for it, such as the SQS queue or SNS topic name.</param>
public sealed record BrokerEntityAddress(string Name)
{
    /// <summary>The URL clients address it by, such as an SQS queue URL; null when the broker has none or it does not exist yet.</summary>
    public string? Url { get; init; }

    /// <summary>The cloud provider's resource id, such as an AWS ARN for access policies; null when the broker has none or it does not exist yet.</summary>
    public string? ResourceId { get; init; }
}
