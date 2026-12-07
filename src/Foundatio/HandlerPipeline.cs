using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio;

/// <summary>
/// Composes the middleware message handlers and jobs run inside: the first registered runs outermost, and each is
/// resolved from the context's <see cref="IHandlerContext.Services"/> for every invocation, so a scoped middleware is
/// the instance the handler or job gets.
/// </summary>
internal static class HandlerPipeline
{
    /// <summary>
    /// Wraps <paramref name="inner"/> in <paramref name="middleware"/>, calling each with <paramref name="invoke"/>.
    /// Returns <paramref name="inner"/> itself when there is no middleware.
    /// </summary>
    public static Func<IServiceProvider, TItem, TContext, CancellationToken, Task> Compose<TItem, TContext, TMiddleware>(
        Func<IServiceProvider, TItem, TContext, CancellationToken, Task> inner,
        IReadOnlyList<Func<IServiceProvider, TMiddleware>> middleware,
        Func<TMiddleware, TItem, TContext, Func<Task>, CancellationToken, Task> invoke) where TContext : IHandlerContext
    {
        var pipeline = inner;
        for (int i = middleware.Count - 1; i >= 0; i--)
        {
            var resolve = middleware[i];
            var next = pipeline;
            pipeline = (services, item, context, cancellationToken) =>
                invoke(resolve(context.Services), item, context, () => next(services, item, context, cancellationToken), cancellationToken);
        }

        return pipeline;
    }

    /// <summary>Runs <paramref name="last"/> once inside <paramref name="middleware"/>, for a call that has no composed pipeline.</summary>
    public static Task Run<TItem, TContext, TMiddleware>(IReadOnlyList<Func<IServiceProvider, TMiddleware>> middleware,
        Func<TMiddleware, TItem, TContext, Func<Task>, CancellationToken, Task> invoke, TItem item, TContext context, Func<Task> last,
        CancellationToken cancellationToken) where TContext : IHandlerContext
    {
        var next = last;
        for (int i = middleware.Count - 1; i >= 0; i--)
        {
            var resolve = middleware[i];
            var inner = next;
            next = () => invoke(resolve(context.Services), item, context, inner, cancellationToken);
        }

        return next();
    }
}
