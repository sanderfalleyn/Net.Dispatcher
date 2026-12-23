namespace Net.Dispatcher;

internal sealed record DapperIdempotencyTable(string Name)
{
    public const string DefaultName = "DispatcherHandledCommands";
}

/// <summary>The handled Commands on the connection of <see cref="DbSession"/>: added in the transaction of the Command.</summary>
internal sealed class DapperIdempotencyStore(DbSession session, DapperIdempotencyTable table) : IIdempotencyStore
{
    public async Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = session.CreateCommand($"SELECT RequestHash, Response, HandledAt FROM {table.Name} WHERE Id = @Id");
        command.AddParameter("@Id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;

        return new HandledCommand(id, reader.GetString(0), reader.StringOrNull(1), DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc));
    }

    public async Task AddAsync(HandledCommand command, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var insert = session.CreateCommand($"INSERT INTO {table.Name} (Id, RequestHash, Response, HandledAt) VALUES (@Id, @RequestHash, @Response, @HandledAt)");
        insert.AddParameter("@Id", command.Id);
        insert.AddParameter("@RequestHash", command.RequestHash);
        insert.AddParameter("@Response", command.Response);
        insert.AddParameter("@HandledAt", command.HandledAt);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> ForgetAsync(DateTime before, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken);
        await using var command = session.CreateCommand($"DELETE FROM {table.Name} WHERE HandledAt < @Before");
        command.AddParameter("@Before", before);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
