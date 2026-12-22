using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher;

/// <summary>Runs the Requests of the Dispatcher on an ADO.NET connection, for Dapper or plain ADO.NET.</summary>
public static class DapperDispatcherBuilderExtensions
{
    /// <summary>
    /// Gives every scope a <see cref="DbSession"/> with a connection of its own, and runs every Command in a
    /// transaction on it: the Dispatcher opens the connection, begins the transaction and commits it after the
    /// Handler. An exception rolls it back. A Request that only reads gets the open connection without a transaction.
    /// </summary>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <param name="createConnection">
    /// Creates the connection, such as <c>_ => new SqlConnection(connectionString)</c>. The Dispatcher opens it when
    /// a Request needs it, and the scope disposes it.
    /// </param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="InvalidOperationException">Another transaction provider was chosen already.</exception>
    public static DispatcherBuilder WithDapper(this DispatcherBuilder builder, Func<IServiceProvider, DbConnection> createConnection)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(createConnection);

        builder.Services.AddScoped(services => new DbSession(createConnection(services)));
        return builder.WithTransactions<DapperTransactions>();
    }
}

internal sealed class DapperTransactions(DbSession session) : ITransactionProvider
{
    public async Task<TResponse> RunCommandAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);

        // Disposing it without a commit rolls it back.
        await using var transaction = await session.Connection.BeginTransactionAsync(cancellationToken);
        session.Transaction = transaction;
        try
        {
            var response = await command();
            await transaction.CommitAsync(cancellationToken);
            return response;
        }
        finally
        {
            session.Transaction = null;
        }
    }

    public async Task<TResponse> RunReadAsync<TResponse>(Func<Task<TResponse>> read, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        return await read();
    }
}
