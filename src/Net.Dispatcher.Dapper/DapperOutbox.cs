using System.Data;
using System.Data.Common;

namespace Net.Dispatcher;

internal sealed record DapperOutboxTable(string Name)
{
    public const string DefaultName = "DispatcherOutbox";
}

/// <summary>
/// The outbox on the connection of <see cref="DbSession"/>, in plain SQL that SQL Server, PostgreSQL, MySQL and SQLite
/// all accept: rows are added in the transaction of the Command.
/// </summary>
internal sealed class DapperOutbox(DbSession session, DapperOutboxTable table) : IOutbox
{
    private const string Columns = "Id, EventId, EventType, Payload, Handler, UserId, UserName, Depth, CreatedAt, Attempts, NextAttemptAt, Error, TraceParent";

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

    public async Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = CreateCommand($"SELECT COUNT(*) FROM {table.Name} WHERE EventId = @EventId AND Handler = @Handler");
        AddParameter(command, "@EventId", eventId);
        AddParameter(command, "@Handler", handler);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    public async Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int count, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);

        // No LIMIT or TOP, which not every database knows: reading stops after count rows.
        var due = new List<OutboxMessage>();
        await using (var select = CreateCommand($"SELECT {Columns} FROM {table.Name} WHERE NextAttemptAt <= @Now ORDER BY NextAttemptAt"))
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
            reader.IsDBNull(10) ? null : DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc),
            StringOrNull(reader, 11))
        {
            TraceParent = StringOrNull(reader, 12),
        };

    private static string? StringOrNull(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
