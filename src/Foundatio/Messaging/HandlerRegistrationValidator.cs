using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Foundatio.Resilience;

namespace Foundatio.Messaging;

/// <summary>Checks registered handlers when the messaging runtime is built, so mistakes fail at startup rather than in production.</summary>
internal static class HandlerRegistrationValidator
{
    /// <summary>
    /// Throws when a durable subscription would be named after a default service name, when a handler or a provisioned
    /// subscription disagrees with its message type's kind, when handlers that share a source, and so share each
    /// delivery, set different delivery settings, or when <see cref="FoundatioMessagingBuilder.RunHandlersWhere"/> runs
    /// some of a source's handlers but not all of them.
    /// </summary>
    /// <param name="runtime">The runtime, with the handlers this process runs.</param>
    /// <param name="registrations">The registrations.</param>
    /// <param name="known">The registered handlers whose sources are known: all of them, but subscribers left out whose options factory failed.</param>
    public static void Validate(MessagingRuntime runtime, MessagingRegistrations registrations, IReadOnlyList<MessageHandlerRegistration> known)
    {
        var handlers = runtime.Handlers;
        if (!runtime.CanNameSubscriptionsByDefault)
        {
            var unnamed = handlers.Where(IsUnnamedServiceSubscription).ToList();
            if (unnamed.Count > 0)
                throw CreateMissingServiceNameException(runtime, unnamed);
        }

        foreach (var handler in handlers)
        {
            var route = runtime.Types.GetRoute(handler.MessageType);
            if (route.Kind == MessageKind.Event && handler.Kind == MessageHandlerKind.Consumer)
                throw new InvalidOperationException($"{route.Name} is an event (MessageKind.Event), so it is published and never reaches a consumer. Register {handler.HandlerName} with AddSubscriber instead of AddConsumer.");
            if (route.Kind == MessageKind.Command && handler.Kind == MessageHandlerKind.Subscriber)
                throw new InvalidOperationException($"{route.Name} is a command (MessageKind.Command), so it is sent and never reaches a subscriber. Register {handler.HandlerName} with AddConsumer instead of AddSubscriber.");
        }

        foreach (var (type, name) in registrations.ProvisionedSubscriptions)
        {
            var route = runtime.Types.GetRoute(type);
            if (route.Kind == MessageKind.Command)
                throw new InvalidOperationException($"{route.Name} is a command (MessageKind.Command), so it is sent and never published, and the subscription {name} that ProvisionSubscription creates for it would never get a message. Remove the ProvisionSubscription call.");
        }

        foreach (var source in handlers.GroupBy(runtime.GetSource))
        {
            var first = source.First();
            foreach (var other in source.Skip(1))
            {
                if (FindDifference(first.ConfiguredOptions, other.ConfiguredOptions) is { } difference)
                    throw new InvalidOperationException(DescribeConflict(source.Key, first, other, difference));
            }
        }

        if (handlers.Count != known.Count)
            ThrowIfASourceIsSplit(runtime, known);
    }

    /// <summary>
    /// Throws when a queue or durable subscription has handlers this process runs and handlers it leaves out. Each
    /// delivery from it goes to one process, so the left-out handlers would miss every delivery this process takes.
    /// Instance subscriptions are exempt: every process gets every copy.
    /// </summary>
    private static void ThrowIfASourceIsSplit(MessagingRuntime runtime, IReadOnlyList<MessageHandlerRegistration> registered)
    {
        var running = runtime.Handlers.ToHashSet();
        var shared = registered.Where(h => h.Kind == MessageHandlerKind.Consumer
            || h.Scope == SubscriptionScope.Service && (h.SubscriptionName is not null || runtime.CanNameSubscriptionsByDefault));
        foreach (var source in shared.GroupBy(runtime.GetSource))
        {
            var runs = source.Where(running.Contains).ToList();
            if (runs.Count == 0 || runs.Count == source.Count())
                continue;

            string Names(IEnumerable<MessageHandlerRegistration> list) => String.Join(", ", list.Select(h => $"{h.HandlerName} ({runtime.Types.GetRoute(h.MessageType).Name})"));
            var (effect, fix) = source.Key.Kind == MessageSourceKind.Queue
                ? ("Each message in it goes to one process, and one that reaches a process without its handler is retried and then dead-lettered",
                    "send the left-out message types to a queue of their own with [Message(Queue = ...)] or MapMessage")
                : ("Each delivery from it goes to one process, which runs only the handlers it kept and completes the message, so the others never see it",
                    "give the left-out subscribers their own SubscriptionOptions.Name, so each group gets a subscription of its own");
            throw new InvalidOperationException(
                $"RunHandlersWhere runs {Names(runs)} in this process but leaves out {Names(source.Where(h => !running.Contains(h)))}, and they share {source.Key}. " +
                $"{effect}. Run all of them in the same processes, or {fix}.");
        }
    }

    public static InvalidOperationException CreateMissingServiceNameException(MessagingRuntime runtime, IEnumerable<MessageHandlerRegistration> subscriptions)
    {
        string list = String.Join(", ", subscriptions.Select(h => $"{h.HandlerName} (topic {runtime.Types.GetRoute(h.MessageType).Topic})").Distinct());
        return new InvalidOperationException(
            $"Set a service name with UseServiceName(\"orders\") inside AddFoundatioMessaging, or with MessagingOptions.ServiceName. " +
            $"It names the durable subscriptions of {list}, and {runtime.TopicTransport.GetType().Name} keeps them under that name: services that share a name split each other's events, " +
            $"and renaming one starts a new subscription. Only the in-memory transport defaults it to the application name (\"{runtime.ServiceName}\"). " +
            "Alternatively, give each subscriber its own SubscriptionOptions.Name.");
    }

    private static bool IsUnnamedServiceSubscription(MessageHandlerRegistration handler)
        => handler is { Kind: MessageHandlerKind.Subscriber, Scope: SubscriptionScope.Service, SubscriptionName: null };

    /// <summary>The first setting the two option sets give different values, compared as written: unset differs from any value.</summary>
    private static (string Setting, string First, string? Other)? FindDifference(HandlerOptions first, HandlerOptions other)
    {
        if (!Equals(first.RetryPolicy, other.RetryPolicy))
        {
            return first.RetryPolicy is { } a && other.RetryPolicy is { } b && a.MaxAttempts == b.MaxAttempts
                ? (nameof(HandlerOptions.RetryPolicy), $"two policies with MaxAttempts {a.MaxAttempts} but different {(Equals(a.Delay, b.Delay) ? "ShouldRetry" : "Delay")} delegates; share one RetryPolicy instance, or build both with RetryPolicy.Exponential, Fixed, ExponentialDelay, FixedDelay and DoNotRetry, which use the same delegate for the same arguments", null)
                : (nameof(HandlerOptions.RetryPolicy), Describe(first.RetryPolicy), Describe(other.RetryPolicy));
        }
        if (first.LeaseDuration != other.LeaseDuration)
            return (nameof(HandlerOptions.LeaseDuration), Describe(first.LeaseDuration), Describe(other.LeaseDuration));
        if (first.MaxConcurrency != other.MaxConcurrency)
            return (nameof(HandlerOptions.MaxConcurrency), Describe(first.MaxConcurrency), Describe(other.MaxConcurrency));

        return null;
    }

    private static string DescribeConflict(MessageSource source, MessageHandlerRegistration first, MessageHandlerRegistration other, (string Setting, string First, string? Other) difference)
    {
        string handlers = first.HandlerName == other.HandlerName ? $"Two {first.HandlerName} handlers" : $"{first.HandlerName} and {other.HandlerName}";
        string kind = source.Kind == MessageSourceKind.Queue ? "a queue" : "a subscription";
        string fix = source.Kind switch
        {
            MessageSourceKind.Queue => "Give them the same settings, or send one of the message types to a queue of its own with [Message(Queue = ...)] or MapMessage.",
            MessageSourceKind.InstanceSubscription => "Give them the same settings, or give one its own SubscriptionOptions.Name so it gets an instance subscription of its own.",
            _ => "Give them the same settings, or give one its own SubscriptionOptions.Name so it gets a subscription of its own."
        };

        string values = difference.Other is null ? difference.First : $"{difference.First} and {difference.Other}";
        return $"{handlers} share {source} but set different {difference.Setting} values ({values}). " +
            $"Handlers that share {kind} share each delivery: one RetryPolicy, LeaseDuration and MaxConcurrency apply to all of them, " +
            $"and when one throws, all of them run again. {fix}";
    }

    private static string Describe(TimeSpan? value) => value?.ToString() ?? "not set";

    private static string Describe(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "not set";

    private static string Describe(RetryPolicy? policy) => policy is null ? "not set" : $"MaxAttempts {policy.MaxAttempts}";
}
