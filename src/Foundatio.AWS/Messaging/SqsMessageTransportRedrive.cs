using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// The SQS redrive policy that moves a message to its source's dead-letter queue once SQS has handed it out
/// <see cref="SqsMessageTransportOptions.MaxReceiveCount"/> times, as a backstop for a message whose handler crashes
/// the process before Foundatio can dead-letter it.
/// </summary>
internal static class SqsMessageTransportRedrive
{
    public static string Create(string deadLetterQueueArn, int maxReceiveCount) => new JsonObject
    {
        ["deadLetterTargetArn"] = deadLetterQueueArn,
        ["maxReceiveCount"] = maxReceiveCount
    }.ToJsonString();

    /// <summary>Whether <paramref name="existingPolicy"/> already moves messages to the queue after that many receives.</summary>
    public static bool Matches(string? existingPolicy, string deadLetterQueueArn, int maxReceiveCount)
    {
        if (String.IsNullOrEmpty(existingPolicy))
            return false;

        JsonNode? policy;
        try
        {
            policy = JsonNode.Parse(existingPolicy);
        }
        catch (JsonException)
        {
            return false;
        }

        if (policy?["deadLetterTargetArn"]?.GetValueKind() != JsonValueKind.String
            || !String.Equals(policy["deadLetterTargetArn"]!.GetValue<string>(), deadLetterQueueArn, StringComparison.Ordinal))
            return false;

        // SQS reports the count as a string; it accepts a number too.
        var count = policy["maxReceiveCount"];
        return count?.GetValueKind() switch
        {
            JsonValueKind.Number => count.GetValue<int>() == maxReceiveCount,
            JsonValueKind.String => Int32.TryParse(count.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value == maxReceiveCount,
            _ => false
        };
    }

    /// <summary>The ARN of another queue in the queue's account and region.</summary>
    public static string? GetQueueArn(string queueArn, string queueName)
    {
        int separator = queueArn.LastIndexOf(':');
        return separator > 0 ? queueArn[..(separator + 1)] + queueName : null;
    }
}
