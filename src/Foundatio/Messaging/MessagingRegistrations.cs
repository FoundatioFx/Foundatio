using System;
using System.Collections.Generic;

namespace Foundatio.Messaging;

/// <summary>Everything added by every <c>AddFoundatioMessaging</c> call, read when the host starts.</summary>
internal sealed class MessagingRegistrations
{
    public List<MessageHandlerRegistration> Handlers { get; } = [];
    public List<(Type Type, string Name, string? Queue, string? Topic, MessageKind Kind)> Maps { get; } = [];

    /// <summary>Set by <see cref="FoundatioMessagingBuilder.UseMessageConventions"/>; null when no call set any.</summary>
    public MessageConventions? Conventions { get; set; }

    /// <summary>Decide, when the runtime is built, which handlers this process runs: those every filter allows.</summary>
    public List<Func<IServiceProvider, MessageHandlerInfo, bool>> HandlerFilters { get; } = [];

    /// <summary>Wrap the <see cref="IMessageClient"/> the service provider gives out, in the order added.</summary>
    public List<Func<IServiceProvider, IMessageClient, IMessageClient>> ClientDecorators { get; } = [];

    /// <summary>Resolve each <see cref="IMessageMiddleware"/> from a handler's scope, outermost first.</summary>
    public List<Func<IServiceProvider, IMessageMiddleware>> Middleware { get; } = [];

    /// <summary>Durable subscriptions of other services to create when the host starts: a message type, whose topic they subscribe to, and their names.</summary>
    public List<(Type Type, string Name)> ProvisionedSubscriptions { get; } = [];
}
