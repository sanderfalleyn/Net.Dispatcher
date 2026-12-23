using System.Data;
using System.Data.Common;

namespace Net.Dispatcher;

internal sealed record DapperOutboxTable(string Name)
{
    public const string DefaultName = "DispatcherOutbox";
}

/// <param name="Name">Null until WithDapperInboxTable: the outbox then recognizes a received event only while it waits.</param>
internal sealed record DapperInboxTable(string? Name);

/// <summary>
/// The outbox on the connection of <see cref="DbSession"/>, in plain SQL that SQL Server, PostgreSQL, MySQL and SQLite
/// all accept: rows are added in the transaction of the Command.
/// </summary>
internal sealed class DapperOutbox(DbSession session, DapperOutboxTable table, DapperInboxTable inbox) : IOutbox
{
    private const string Columns = "Id, EventId, EventType, Payload, Handler, UserId, UserName, Depth, CreatedAt, Attempts, NextAttemptAt, Error, TraceParent";

    public bool RemembersReceived => inbox.Name is not null;

    public async Task AddAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        foreach (var message in messages)
        {
            await using var command = CreateCommand(
                $"INSERT INTO {table.Name} ({Columns}) VALUES (@Id, @EventId, @EventType, @Payload, @Handler, @UserId, @UserName, @Depth, @CreatedAt, @Attempts, @NextAttemptAt, @Error, @TraceParent)");
            AddParameter(command, "@Id", message.Id);
            AddParameter(command, "@EventId", message.EventId);
            AddParameter(command, "@EventType", message.EventType);
            AddParameter(command, "@Payload", message.Payload);
            AddParameter(command, "@Handler", message.Handler);
            AddParameter(command, "@UserId", message.UserId);
            AddParameter(command, "@UserName", message.UserName);
            AddParameter(command, "@Depth", message.Depth);
            AddParameter(command, "@CreatedAt", message.CreatedAt);
            AddParameter(command, "@Attempts", message.Attempts);
            AddParameter(command, "@NextAttemptAt", message.NextAttemptAt, DbType.DateTime);
            AddParameter(command, "@Error", message.Error);
            AddParameter(command, "@TraceParent", message.TraceParent);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken) => ContainsAsync(table.Name, eventId, handler, cancellationToken);

    public async Task<bool> ReceiveAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        if (await ContainsAsync(inbox.Name ?? table.Name, message.EventId, message.Handler!, cancellationToken)) return false;

        if (inbox.Name is { } inboxTable)
        {
            // When two copies arrive at the same time, the key lets one of them commit; the broker brings the other again.
            await using var command = CreateCommand($"INSERT INTO {inboxTable} (EventId, Handler, ReceivedAt) VALUES (@EventId, @Handler, @ReceivedAt)");
            AddParameter(command, "@EventId", message.EventId);
            AddParameter(command, "@Handler", message.Handler);
            AddParameter(command, "@ReceivedAt", message.CreatedAt);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await AddAsync([message], cancellationToken);
        return true;
    }

    public async Task<int> ForgetReceivedAsync(DateTime before, CancellationToken cancellationToken)
    {
        if (inbox.Name is not { } inboxTable) return 0;

        await session.OpenAsync(cancellationToken);
        await using var command = CreateCommand($"DELETE FROM {inboxTable} WHERE ReceivedAt < @Before");
        AddParameter(command, "@Before", before);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int count, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);

        var due = new List<OutboxMessage>();
        await using (var select = CreateCommand($"SELECT {Columns} FROM {table.Name} WHERE NextAttemptAt <= @Now ORDER BY NextAttemptAt{Limit(count)}"))
        {
            AddParameter(select, "@Now", now);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (due.Count < count && await reader.ReadAsync(cancellationToken))
            {
                due.Add(Read(reader));
            }
        }

        var claimed = new List<OutboxMessage>();
        foreach (var message in due)
        {
            // Another instance that claimed it first counted the attempt already.
            await using var update = CreateCommand($"UPDATE {table.Name} SET Attempts = @Attempts, NextAttemptAt = @LockedUntil WHERE Id = @Id AND Attempts = @Seen");
            AddParameter(update, "@Attempts", message.Attempts + 1);
            AddParameter(update, "@LockedUntil", lockedUntil);
            AddParameter(update, "@Id", message.Id);
            AddParameter(update, "@Seen", message.Attempts);
            if (await update.ExecuteNonQueryAsync(cancellationToken) is 1)
            {
                claimed.Add(message with { Attempts = message.Attempts + 1, NextAttemptAt = lockedUntil });
            }
        }

        return claimed;
    }

    public async Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = CreateCommand($"DELETE FROM {table.Name} WHERE Id = @Id");
        AddParameter(command, "@Id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) is 1;
    }

    public async Task FailAsync(Guid id, string error, DateTime? nextAttemptAt, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = CreateCommand($"UPDATE {table.Name} SET Error = @Error, NextAttemptAt = @NextAttemptAt WHERE Id = @Id");
        AddParameter(command, "@Error", error);
        AddParameter(command, "@NextAttemptAt", nextAttemptAt, DbType.DateTime);
        AddParameter(command, "@Id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OutboxStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);

        // COUNT and MIN of a column skip the rows given up, where it is null.
        await using var command = CreateCommand($"SELECT COUNT(*), COUNT(NextAttemptAt), MIN(NextAttemptAt) FROM {table.Name}");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var total = Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
        var waiting = Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture);
        return new OutboxStatus(waiting, UtcOrNull(reader, 2), total - waiting);
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetGivenUpAsync(int count, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        var givenUp = new List<OutboxMessage>();
        await using var command = CreateCommand($"SELECT {Columns} FROM {table.Name} WHERE NextAttemptAt IS NULL ORDER BY CreatedAt{Limit(count)}");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (givenUp.Count < count && await reader.ReadAsync(cancellationToken))
        {
            givenUp.Add(Read(reader));
        }

        return givenUp;
    }

    public async Task<int> RetryGivenUpAsync(Guid? id, DateTime nextAttemptAt, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = CreateCommand($"UPDATE {table.Name} SET Attempts = 0, NextAttemptAt = @NextAttemptAt WHERE NextAttemptAt IS NULL{(id is null ? "" : " AND Id = @Id")}");
        AddParameter(command, "@NextAttemptAt", nextAttemptAt);
        if (id is { } one)
        {
            AddParameter(command, "@Id", one);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RemoveGivenUpAsync(Guid id, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = CreateCommand($"DELETE FROM {table.Name} WHERE Id = @Id AND NextAttemptAt IS NULL");
        AddParameter(command, "@Id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) is 1;
    }

    private async Task<bool> ContainsAsync(string tableName, Guid eventId, string handler, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = CreateCommand($"SELECT COUNT(*) FROM {tableName} WHERE EventId = @EventId AND Handler = @Handler");
        AddParameter(command, "@EventId", eventId);
        AddParameter(command, "@Handler", handler);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    // Databases differ in how a query says how many rows it wants. For another connection, such as a wrapper of a
    // profiler, the query asks for all rows, and reading stops after count.
    private string Limit(int count) => session.Connection.GetType().Name switch
    {
        "SqlConnection" => $" OFFSET 0 ROWS FETCH NEXT {count.ToString(System.Globalization.CultureInfo.InvariantCulture)} ROWS ONLY",
        "NpgsqlConnection" or "MySqlConnection" or "SqliteConnection" or "SQLiteConnection" => $" LIMIT {count.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        _ => "",
    };

    private DbCommand CreateCommand(string sql)
    {
        var command = session.Connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = session.Transaction;
        return command;
    }

    // The type of a value is left to the database driver; a null needs one, which defaults to a string.
    private static void AddParameter(DbCommand command, string name, object? value, DbType typeOfNull = DbType.String)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null)
        {
            parameter.DbType = typeOfNull;
        }

        command.Parameters.Add(parameter);
    }

    private static OutboxMessage Read(DbDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            StringOrNull(reader, 4),
            StringOrNull(reader, 5),
            StringOrNull(reader, 6),
            reader.GetInt32(7),
            DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc),
            reader.GetInt32(9),
            UtcOrNull(reader, 10),
            StringOrNull(reader, 11))
        {
            TraceParent = StringOrNull(reader, 12),
        };

    private static DateTime? UtcOrNull(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    private static string? StringOrNull(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
