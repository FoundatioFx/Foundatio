using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Testing;
using Foundatio.Utility;

namespace Foundatio.Messaging;

internal sealed class EventSubscriber(MessagingRuntime runtime, IReadOnlyList<Func<IServiceProvider, IMessageMiddleware>> middleware) : IEventSubscriber
{
    public async Task<IAsyncDisposable> SubscribeAsync<T>(Func<T, IMessageContext, CancellationToken, Task> handler, SubscriptionOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(handler);
        options ??= new SubscriptionOptions();
        options.Validate();
        options = options with { Scope = options.Scope ?? SubscriptionScope.Instance };

        var route = runtime.Types.GetRoute(typeof(T));
        if (route.Kind == MessageKind.Command)
            throw new InvalidOperationException($"{route.Name} is a command (MessageKind.Command), which is sent to one consumer and never published, so a subscription to it would never get a message. Register a consumer with AddConsumer instead of subscribing.");

        var registration = MessageHandlerRegistration.ForDelegate(handler, MessageHandlerKind.Subscriber, options);
        registration.Resolve(EmptyServiceProvider.Instance, o => o, runtime.Options.TestRetryDelay);
        registration.UseMiddleware(middleware);
        runtime.RegisterDerivedTypes(typeof(T));
        var processor = await runtime.StartProcessorAsync(runtime.GetSource(registration), [registration], retryInBackground: false, cancellationToken).AnyContext();
        return new AsyncDisposableAction(() => runtime.StopProcessorAsync(processor));
    }
}
