using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher;

/// <summary>Maps the outbox of the Dispatcher's events in the app's DbContext.</summary>
public static class OutboxModelBuilderExtensions
{
    /// <summary>
    /// Maps <see cref="OutboxMessage"/> to <paramref name="table"/>, the table in which WithEvents stores the events of a
    /// Command, in its transaction: call it in <c>OnModelCreating</c>, and add a migration.
    /// </summary>
    /// <param name="modelBuilder">The model of the DbContext.</param>
    /// <param name="table">The name of the table.</param>
    /// <returns><paramref name="modelBuilder"/>.</returns>
    public static ModelBuilder AddDispatcherOutbox(this ModelBuilder modelBuilder, string table = "DispatcherOutbox")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            // What ToTable does, without a dependency on EF Core Relational.
            entity.HasAnnotation("Relational:TableName", table);
            entity.HasKey(message => message.Id);
            entity.Property(message => message.Id).ValueGeneratedNever();
            entity.Property(message => message.EventType).HasMaxLength(500);
            entity.Property(message => message.Handler).HasMaxLength(500);
            entity.Property(message => message.UserId).HasMaxLength(450);
            entity.Property(message => message.UserName).HasMaxLength(256);
            entity.Property(message => message.Error).HasMaxLength(2000);
            entity.Property(message => message.TraceParent).HasMaxLength(100);
            entity.HasIndex(message => message.NextAttemptAt);
            entity.HasIndex(message => new { message.EventId, message.Handler });
        });
        return modelBuilder;
    }
}

/// <summary>The outbox in the DbContext: rows are added to the changes of the Command, and saved with them.</summary>
internal sealed class EntityFrameworkCoreOutbox<TDbContext>(TDbContext db) : IOutbox
    where TDbContext : DbContext
{
    private DbSet<OutboxMessage> Messages =>
        db.Model.FindEntityType(typeof(OutboxMessage)) is not null
            ? db.Set<OutboxMessage>()
            : throw new InvalidOperationException($"{typeof(TDbContext).Name} has no outbox for the events: call modelBuilder.AddDispatcherOutbox() in its OnModelCreating, and add a migration.");

    public Task AddAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        Messages.AddRange(messages);
        return Task.CompletedTask;
    }

    public Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken) =>
        Messages.AnyAsync(message => message.EventId == eventId && message.Handler == handler, cancellationToken);

    public async Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int count, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken)
    {
        var due = await Messages.AsNoTracking()
            .Where(message => message.NextAttemptAt <= now)
            .OrderBy(message => message.NextAttemptAt)
            .Take(count)
            .ToListAsync(cancellationToken);

        var claimed = new List<OutboxMessage>();
        foreach (var message in due)
        {
            // Another instance that claimed it first counted the attempt already.
            var updated = await Messages
                .Where(row => row.Id == message.Id && row.Attempts == message.Attempts)
                .ExecuteUpdateAsync(row => row.SetProperty(column => column.Attempts, message.Attempts + 1).SetProperty(column => column.NextAttemptAt, (DateTime?)lockedUntil), cancellationToken);
            if (updated is 1)
            {
                claimed.Add(message with { Attempts = message.Attempts + 1, NextAttemptAt = lockedUntil });
            }
        }

        return claimed;
    }

    public async Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken) =>
        await Messages.Where(message => message.Id == id).ExecuteDeleteAsync(cancellationToken) is 1;

    public Task FailAsync(Guid id, string error, DateTime? nextAttemptAt, CancellationToken cancellationToken) =>
        Messages.Where(message => message.Id == id)
            .ExecuteUpdateAsync(row => row.SetProperty(column => column.Error, error).SetProperty(column => column.NextAttemptAt, nextAttemptAt), cancellationToken);
}
