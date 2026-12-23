using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher;

/// <summary>Runs the Requests of the Dispatcher against EF Core.</summary>
public static class EntityFrameworkCoreDispatcherBuilderExtensions
{
    /// <summary>
    /// Runs every Command in a transaction of <typeparamref name="TDbContext"/>: the Dispatcher begins it, saves the
    /// changes after the Handler and commits. An exception rolls it back. With a retrying execution strategy, such as
    /// <c>EnableRetryOnFailure</c>, a transient failure runs the Command again in a new transaction, Handler included.
    /// A row whose concurrency token changed in the meantime becomes a <see cref="ConflictException"/>.
    /// A Request that only reads gets a DbContext that does not track changes. Events of WithEvents go into the table
    /// of <see cref="OutboxModelBuilderExtensions.AddDispatcherOutbox"/>, which the DbContext must map.
    /// </summary>
    /// <typeparam name="TDbContext">The app's DbContext. Register it as a scoped service, as <c>AddDbContext</c> does.</typeparam>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="InvalidOperationException">Another transaction provider was chosen already.</exception>
    public static DispatcherBuilder WithEntityFrameworkCore<TDbContext>(this DispatcherBuilder builder)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithTransactions<EntityFrameworkCoreTransactions<TDbContext>>()
            .WithOutbox<EntityFrameworkCoreOutbox<TDbContext>>()
            .WithIdempotencyStore<EntityFrameworkCoreIdempotencyStore<TDbContext>>();
    }
}

/// <remarks>
/// In a Web API the Requests of one HTTP request share the DbContext, so this leaves it as it found it:
/// a reading Request restores the tracking behaviour, and a failed Command forgets the changes that were rolled back.
/// </remarks>
internal sealed class EntityFrameworkCoreTransactions<TDbContext>(TDbContext db) : ITransactionProvider
    where TDbContext : DbContext
{
    public async Task<TResponse> RunCommandAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken)
    {
        // A retrying strategy, such as EnableRetryOnFailure, allows a transaction only inside it, and runs the whole
        // attempt again on a transient failure. The strategy EF Core uses without one runs it once.
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(attemptCancellation => RunInTransactionAsync(command, attemptCancellation), cancellationToken);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new ConflictException(innerException: exception);
        }
    }

    public async Task<TResponse> RunReadAsync<TResponse>(Func<Task<TResponse>> read, CancellationToken cancellationToken)
    {
        var trackingBehavior = db.ChangeTracker.QueryTrackingBehavior;
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        try
        {
            return await read();
        }
        finally
        {
            db.ChangeTracker.QueryTrackingBehavior = trackingBehavior;
        }
    }

    private async Task<TResponse> RunInTransactionAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var response = await command();
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return response;
        }
        catch
        {
            // Otherwise a retry would add them a second time, and the next SaveChangesAsync on this DbContext would still save them.
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
