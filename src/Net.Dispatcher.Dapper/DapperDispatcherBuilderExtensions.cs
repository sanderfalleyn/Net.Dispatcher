using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Net.Dispatcher;

/// <summary>Runs the Requests of the Dispatcher on an ADO.NET connection, for Dapper or plain ADO.NET.</summary>
public static partial class DapperDispatcherBuilderExtensions
{
    /// <summary>
    /// Gives every scope a <see cref="DbSession"/> with a connection of its own, and runs every Command in a
    /// transaction on it: the Dispatcher opens the connection, begins the transaction and commits it after the
    /// Handler. An exception rolls it back. A Request that only reads gets the open connection without a transaction.
    /// Events of WithEvents go into the table DispatcherOutbox, in the transaction of the Command: create it with the
    /// script in the README, or choose another table with <see cref="WithDapperOutboxTable"/>.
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
        builder.Services.TryAddSingleton(new DapperOutboxTable(DapperOutboxTable.DefaultName));
        builder.Services.TryAddSingleton(new DapperInboxTable(Name: null));
        builder.Services.TryAddSingleton(new DapperIdempotencyTable(DapperIdempotencyTable.DefaultName));
        return builder.WithTransactions<DapperTransactions>().WithOutbox<DapperOutbox>().WithIdempotencyStore<DapperIdempotencyStore>();
    }

    /// <summary>Stores the events of WithEvents in <paramref name="table"/> instead of DispatcherOutbox.</summary>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <param name="table">The name of the table, such as <c>dispatcher.Outbox</c>: letters, digits and underscores, with an optional schema.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="table"/> is not a plain table name.</exception>
    public static DispatcherBuilder WithDapperOutboxTable(this DispatcherBuilder builder, string table)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ThrowIfNoTableName(table);

        builder.Services.Replace(ServiceDescriptor.Singleton(new DapperOutboxTable(table)));
        return builder;
    }

    /// <summary>
    /// Remembers in <paramref name="table"/> which events a message broker brought, such as with WithRabbitMq, so an event
    /// that it brings again after its handler ran is skipped. Create the table with the script in the README first.
    /// </summary>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <param name="table">The name of the table, such as <c>dispatcher.Inbox</c>: letters, digits and underscores, with an optional schema.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="table"/> is not a plain table name.</exception>
    public static DispatcherBuilder WithDapperInboxTable(this DispatcherBuilder builder, string table = "DispatcherInbox")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ThrowIfNoTableName(table);

        builder.Services.Replace(ServiceDescriptor.Singleton(new DapperInboxTable(table)));
        return builder;
    }

    /// <summary>Stores the handled Commands of WithIdempotency in <paramref name="table"/> instead of DispatcherHandledCommands.</summary>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <param name="table">The name of the table, such as <c>dispatcher.HandledCommands</c>: letters, digits and underscores, with an optional schema.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="table"/> is not a plain table name.</exception>
    public static DispatcherBuilder WithDapperIdempotencyTable(this DispatcherBuilder builder, string table)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ThrowIfNoTableName(table);

        builder.Services.Replace(ServiceDescriptor.Singleton(new DapperIdempotencyTable(table)));
        return builder;
    }

    // The name goes into the SQL as it is.
    private static void ThrowIfNoTableName(string table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!TableName().IsMatch(table)) throw new ArgumentException($"'{table}' is not a plain table name: use letters, digits and underscores, with an optional schema, such as dispatcher.Outbox.", nameof(table));
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex TableName();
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
