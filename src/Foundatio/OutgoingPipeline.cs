using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Utility;
using Microsoft.Extensions.DependencyInjection;

namespace Foundatio;

/// <summary>
/// Runs the app's <see cref="IOutgoingMiddleware"/> around a send, publish or enqueue, in the caller's scope. The
/// clients the service provider gives out when there is middleware are created for each resolution, so each knows
/// the scope it was resolved from.
/// </summary>
internal sealed class OutgoingPipeline
{
    private readonly IReadOnlyList<Func<IServiceProvider, IOutgoingMiddleware>> _middleware;
    private readonly IServiceProvider _root;
    private readonly IServiceScopeFactory _scopeFactory;

    /// <param name="middleware">The app's middleware, outermost first.</param>
    /// <param name="root">The root service provider, which is no caller's scope.</param>
    /// <param name="scopeFactory">Creates a scope for a call that comes from no scope.</param>
    public OutgoingPipeline(IReadOnlyList<Func<IServiceProvider, IOutgoingMiddleware>> middleware, IServiceProvider root, IServiceScopeFactory scopeFactory)
    {
        _middleware = middleware;
        _root = root;
        _scopeFactory = scopeFactory;
    }

    /// <summary>True when the app registered no outgoing middleware, so the clients need no wrapper.</summary>
    public bool IsEmpty => _middleware.Count == 0;

    /// <summary>The caller's scope a client resolved from <paramref name="services"/> runs its calls in, or null for the root provider.</summary>
    public IServiceProvider? ScopeOf(IServiceProvider services) => ReferenceEquals(services, _root) ? null : services;

    /// <summary>
    /// Runs the middleware for one call, then <paramref name="send"/> with the context they leave, whose headers
    /// (<see cref="OutgoingContext.HeaderValues"/>) and group key the call sends with, and returns what it returned.
    /// The call runs in <paramref name="scope"/>, else the handler's or job's scope of the async flow, else a scope
    /// created for it.
    /// </summary>
    public async Task<TResult> InvokeAsync<TResult>(OutgoingKind kind, IReadOnlyList<object> messages, string? jobName, object? arguments,
        IReadOnlyDictionary<string, string>? headers, string? groupKey, IServiceProvider? scope, Func<OutgoingContext, Task<TResult>> send,
        CancellationToken cancellationToken)
    {
        scope ??= MessageContext.Current?.Services ?? JobRunContext.Current?.Services;
        AsyncServiceScope? created = null;
        if (scope is null)
        {
            created = _scopeFactory.CreateAsyncScope();
            scope = created.Value.ServiceProvider;
        }

        try
        {
            var context = new OutgoingContext(kind, messages, jobName, arguments, headers, groupKey, scope);
            var result = default(TResult);
            bool sent = false;
            Func<Task> next = async () =>
            {
                sent = true;
                result = await send(context).AnyContext();
            };

            for (int i = _middleware.Count - 1; i >= 0; i--)
            {
                var resolve = _middleware[i];
                var inner = next;
                next = () => resolve(context.Services).InvokeAsync(context, inner, cancellationToken);
            }

            await next().AnyContext();
            if (!sent)
            {
                throw new InvalidOperationException(kind == OutgoingKind.Enqueue
                    ? $"An outgoing middleware returned without calling next, so job {jobName} was not enqueued. Throw to stop an enqueue."
                    : $"An outgoing middleware returned without calling next, so {messages.Count} message(s) were not {(kind == OutgoingKind.Send ? "sent" : "published")}. Throw to stop a send.");
            }

            return result!;
        }
        finally
        {
            if (created is { } owned)
                await owned.DisposeAsync().AnyContext();
        }
    }
}
