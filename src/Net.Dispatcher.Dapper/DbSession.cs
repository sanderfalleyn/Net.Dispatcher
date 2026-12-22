using System.Data;
using System.Data.Common;

namespace Net.Dispatcher;

/// <summary>
/// The database connection of a Request, for Dapper or plain ADO.NET: inject it into a Handler. The connection is open
/// while the Request runs. In a Command, pass <see cref="Transaction"/> to every call, as in
/// <c>session.Connection.ExecuteAsync(sql, parameters, session.Transaction)</c>.
/// </summary>
public sealed class DbSession : IDisposable, IAsyncDisposable
{
    // Internal: WithDapper creates one per scope.
    internal DbSession(DbConnection connection)
    {
        Connection = connection;
    }

    /// <summary>The connection, open while the Request runs.</summary>
    public DbConnection Connection { get; }

    /// <summary>The transaction of the Command that runs; null in a Request that only reads.</summary>
    public DbTransaction? Transaction { get; internal set; }

    /// <inheritdoc />
    public void Dispose() => Connection.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Connection.DisposeAsync();

    internal async Task OpenAsync(CancellationToken cancellationToken)
    {
        if (Connection.State is ConnectionState.Closed)
        {
            await Connection.OpenAsync(cancellationToken);
        }
    }
}
