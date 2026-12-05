using System;

namespace Foundatio.Messaging;

/// <summary>
/// Names and routes every message type that doesn't name itself, so a catalog of types follows one rule instead of a
/// <see cref="FoundatioMessagingBuilder.MapMessage{T}"/> call or a <see cref="MessageAttribute"/> per type. Set them
/// with <see cref="FoundatioMessagingBuilder.UseMessageConventions"/>, the same way in every service that shares the types.
/// </summary>
/// <remarks>
/// A convention fills only what a type leaves unset: <see cref="FoundatioMessagingBuilder.MapMessage{T}"/> wins, then
/// <see cref="MessageAttribute"/>, then the convention, then the default. A convention that returns null leaves that
/// type to the next one. Each runs once per type, the first time the type is used, and must give the same answer in
/// every process.
/// </remarks>
public sealed class MessageConventions
{
    /// <summary>The wire name of a type, for example <c>type => $"orders.{Kebab(type.Name)}"</c>. Defaults to the type's full name.</summary>
    public Func<Type, string?>? Name { get; set; }

    /// <summary>The queue <see cref="IMessageClient.SendAsync{T}"/> delivers a type to. Defaults to its name.</summary>
    public Func<Type, string?>? Queue { get; set; }

    /// <summary>The topic <see cref="IMessageClient.PublishAsync{T}"/> delivers a type to. Defaults to its name.</summary>
    public Func<Type, string?>? Topic { get; set; }

    /// <summary>
    /// Whether a type is a command or an event, for example from a marker interface:
    /// <c>type => typeof(ICommand).IsAssignableFrom(type) ? MessageKind.Command : MessageKind.Unspecified</c>. Return
    /// <see cref="MessageKind.Unspecified"/> to leave a type undeclared.
    /// </summary>
    public Func<Type, MessageKind>? Kind { get; set; }
}
