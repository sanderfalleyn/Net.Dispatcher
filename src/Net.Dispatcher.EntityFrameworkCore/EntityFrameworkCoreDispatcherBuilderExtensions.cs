using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher;

/// <summary>Runs the Requests of the Dispatcher against EF Core.</summary>
public static class EntityFrameworkCoreDispatcherBuilderExtensions
{
    /// <summary>
    /// Runs every Command in a transaction of <typeparamref name="TDbContext"/>: the Dispatcher begins it, saves the
    /// changes after the Handler and commits. An exception rolls it back. A Request that only reads gets a DbContext
    /// that does not track changes.
    /// </summary>
    /// <typeparam name="TDbContext">The app's DbContext. Register it as a scoped service, as <c>AddDbContext</c> does.</typeparam>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="InvalidOperationException">Another transaction provider was chosen already.</exception>
    public static DispatcherBuilder WithEntityFrameworkCore<TDbContext>(this DispatcherBuilder builder)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithTransactions<EntityFrameworkCoreTransactions<TDbContext>>();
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
            // Otherwise the next SaveChangesAsync on this DbContext would still save them.
            db.ChangeTracker.Clear();
            throw;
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
}
