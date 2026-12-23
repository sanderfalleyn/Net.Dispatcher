using NHibernate;

namespace Net.Dispatcher;

/// <summary>Runs the Requests of the Dispatcher against NHibernate.</summary>
public static class NHibernateDispatcherBuilderExtensions
{
    /// <summary>
    /// Runs every Command in a transaction of the <see cref="ISession"/> of its scope: the Dispatcher begins it,
    /// flushes the session after the Handler and commits. An exception rolls it back and clears the session.
    /// A Request that only reads never flushes. Events of WithEvents go into the table of
    /// <see cref="OutboxConfigurationExtensions.AddDispatcherOutbox"/>, which the session factory must map.
    /// </summary>
    /// <remarks>
    /// Register the session as a scoped service yourself, such as
    /// <c>services.AddScoped(provider => provider.GetRequiredService&lt;ISessionFactory&gt;().OpenSession())</c>.
    /// </remarks>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="InvalidOperationException">Another transaction provider was chosen already.</exception>
    public static DispatcherBuilder WithNHibernate(this DispatcherBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithTransactions<NHibernateTransactions>().WithOutbox<NHibernateOutbox>();
    }
}

internal sealed class NHibernateTransactions(ISession session) : ITransactionProvider
{
    public async Task<TResponse> RunCommandAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken)
    {
        // Disposing it without a commit rolls it back.
        using var transaction = session.BeginTransaction();
        try
        {
            var response = await command();
            await session.FlushAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return response;
        }
        catch
        {
            // The session still holds the changes that were rolled back; in a Web API the next Command would flush them.
            session.Clear();
            throw;
        }
    }

    public async Task<TResponse> RunReadAsync<TResponse>(Func<Task<TResponse>> read, CancellationToken cancellationToken)
    {
        var flushMode = session.FlushMode;
        session.FlushMode = FlushMode.Manual;
        try
        {
            return await read();
        }
        finally
        {
            session.FlushMode = flushMode;
        }
    }
}
