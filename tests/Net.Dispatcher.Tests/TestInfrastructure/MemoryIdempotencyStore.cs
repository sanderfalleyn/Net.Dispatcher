namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>What <see cref="MemoryIdempotencyStore"/> holds: a singleton, as a database would be.</summary>
public sealed class HandledCommands
{
    public Dictionary<string, HandledCommand> ById { get; } = [];

    /// <summary>Commits just before the Command that is being tested does, as another server could.</summary>
    public Func<HandledCommand, HandledCommand>? Winner { get; set; }
}

/// <summary>A store of an app's own, without a transaction provider.</summary>
public sealed class MemoryIdempotencyStore(HandledCommands commands) : IIdempotencyStore
{
    public Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken) => Task.FromResult(commands.ById.GetValueOrDefault(id));

    public Task AddAsync(HandledCommand command, CancellationToken cancellationToken)
    {
        if (commands.Winner is { } winner)
        {
            commands.ById.Add(command.Id, winner(command));
        }

        // Throws for an id that exists, as a primary key does.
        commands.ById.Add(command.Id, command);
        return Task.CompletedTask;
    }

    public Task<int> ForgetAsync(DateTime before, CancellationToken cancellationToken)
    {
        var old = commands.ById.Values.Where(command => command.HandledAt < before).ToList();
        old.ForEach(command => commands.ById.Remove(command.Id));
        return Task.FromResult(old.Count);
    }
}
