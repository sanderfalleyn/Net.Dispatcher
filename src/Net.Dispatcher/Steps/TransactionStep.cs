using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher.Steps;

/// <summary>
/// A Command runs in a transaction that this step opens, saves and commits; an exception rolls it back.
/// A reading Request gets no transaction, and its DbContext does not track changes.
/// </summary>
/// <remarks>
/// In a Web API the Requests of one HTTP request share the DbContext, so this step leaves it as it found it:
/// a reading Request restores the tracking behaviour, and a failed Command forgets the changes that were rolled back.
/// </remarks>
internal sealed class TransactionStep<TRequest, TResponse>(DispatcherDbContext dispatcherDb) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };

    public Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken) =>
        isCommand ? RunCommandAsync(dispatcherDb.Context, next, cancellationToken) : ReadAsync(dispatcherDb.Context, next);

    private static async Task<TResponse> ReadAsync(DbContext db, Func<Task<TResponse>> next)
    {
        var trackingBehavior = db.ChangeTracker.QueryTrackingBehavior;
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        try
        {
            return await next();
        }
        finally
        {
            db.ChangeTracker.QueryTrackingBehavior = trackingBehavior;
        }
    }

    private static async Task<TResponse> RunCommandAsync(DbContext db, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var response = await next();
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return response;
        }
        catch
        {
            // Otherwise the next SaveChangesAsync on this DbContext would still save them.
            db.ChangeTracker.Clear();
            throw;
        }
    }
}

/// <summary>The app's DbContext, of the type that was passed to AddDispatcher, from the Request's scope.</summary>
internal sealed record DispatcherDbContext(DbContext Context);
