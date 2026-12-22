using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher.Steps;

/// <summary>
/// A Command runs in a transaction that this step opens, saves and commits; an exception rolls it back.
/// A reading Request gets no transaction, and its DbContext does not track changes.
/// </summary>
internal sealed class TransactionStep<TRequest, TResponse>(DispatcherDbContext dispatcherDb) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };

    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        var db = dispatcherDb.Context;
        if (!isCommand)
        {
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            return await next();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var response = await next();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }
}

/// <summary>The app's DbContext, of the type that was passed to AddDispatcher, from the Request's scope.</summary>
internal sealed record DispatcherDbContext(DbContext Context);
