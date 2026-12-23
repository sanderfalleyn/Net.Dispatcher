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

    /// <summary>
    /// Maps <see cref="InboxEntry"/> to <paramref name="table"/>, next to the outbox: only for an app that gets its events
    /// from a message broker, such as with WithRabbitMq. It lets the Dispatcher recognize an event that the broker brings
    /// again after its handler ran. Call it in <c>OnModelCreating</c>, and add a migration.
    /// </summary>
    /// <param name="modelBuilder">The model of the DbContext.</param>
    /// <param name="table">The name of the table.</param>
    /// <returns><paramref name="modelBuilder"/>.</returns>
    public static ModelBuilder AddDispatcherInbox(this ModelBuilder modelBuilder, string table = "DispatcherInbox")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        modelBuilder.Entity<InboxEntry>(entity =>
        {
            entity.HasAnnotation("Relational:TableName", table);
            entity.HasKey(entry => new { entry.EventId, entry.Handler });

            // Together with the id within the 900 bytes that SQL Server allows for a key.
            entity.Property(entry => entry.Handler).HasMaxLength(400);
            entity.HasIndex(entry => entry.ReceivedAt);
        });
        return modelBuilder;
    }
}

/// <summary>An event that a message broker brought for one of the app's handlers: a row of the inbox.</summary>
/// <param name="EventId">The id of the event.</param>
/// <param name="Handler">The name of the handler.</param>
/// <param name="ReceivedAt">When it arrived, in UTC.</param>
public sealed record InboxEntry(Guid EventId, string Handler, DateTime ReceivedAt);

/// <summary>The outbox in the DbContext: rows are added to the changes of the Command, and saved with them.</summary>
internal sealed class EntityFrameworkCoreOutbox<TDbContext>(TDbContext db) : IOutbox
    where TDbContext : DbContext
{
    private DbSet<OutboxMessage> Messages =>
        db.Model.FindEntityType(typeof(OutboxMessage)) is not null
            ? db.Set<OutboxMessage>()
            : throw new InvalidOperationException($"{typeof(TDbContext).Name} has no outbox for the events: call modelBuilder.AddDispatcherOutbox() in its OnModelCreating, and add a migration.");

    public bool RemembersReceived => db.Model.FindEntityType(typeof(InboxEntry)) is not null;

    public Task AddAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        Messages.AddRange(messages);
        return Task.CompletedTask;
    }

    public Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken) =>
        Messages.AnyAsync(message => message.EventId == eventId && message.Handler == handler, cancellationToken);

    public Task<bool> HasReceivedAsync(Guid eventId, string handler, CancellationToken cancellationToken) =>
        RemembersReceived
            ? db.Set<InboxEntry>().AnyAsync(entry => entry.EventId == eventId && entry.Handler == handler, cancellationToken)
            : ContainsAsync(eventId, handler, cancellationToken);

    public async Task<bool> ReceiveAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        if (await HasReceivedAsync(message.EventId, message.Handler!, cancellationToken)) return false;

        if (RemembersReceived)
        {
            // When two copies arrive at the same time, the key lets one of them commit; the broker brings the other again.
            db.Add(new InboxEntry(message.EventId, message.Handler!, message.CreatedAt));
        }

        Messages.Add(message);
        return true;
    }

    public Task<int> ForgetReceivedAsync(DateTime before, CancellationToken cancellationToken) =>
        RemembersReceived
            ? db.Set<InboxEntry>().Where(entry => entry.ReceivedAt < before).ExecuteDeleteAsync(cancellationToken)
            : Task.FromResult(0);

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

    public Task ReleaseAsync(OutboxMessage message, DateTime nextAttemptAt, CancellationToken cancellationToken) =>
        Messages.Where(row => row.Id == message.Id && row.Attempts == message.Attempts)
            .ExecuteUpdateAsync(row => row.SetProperty(column => column.Attempts, message.Attempts - 1).SetProperty(column => column.NextAttemptAt, (DateTime?)nextAttemptAt), cancellationToken);

    public async Task<OutboxStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var waiting = await Messages.CountAsync(message => message.NextAttemptAt != null, cancellationToken);
        var givenUp = await Messages.CountAsync(message => message.NextAttemptAt == null, cancellationToken);
        var next = await Messages
            .Where(message => message.NextAttemptAt != null)
            .OrderBy(message => message.NextAttemptAt)
            .Select(message => message.NextAttemptAt)
            .FirstOrDefaultAsync(cancellationToken);
        return new OutboxStatus(waiting, next is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, givenUp);
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetGivenUpAsync(int count, CancellationToken cancellationToken)
    {
        var givenUp = await Messages.AsNoTracking()
            .Where(message => message.NextAttemptAt == null)
            .OrderBy(message => message.CreatedAt)
            .Take(count)
            .ToListAsync(cancellationToken);
        return [.. givenUp.Select(message => message with { CreatedAt = DateTime.SpecifyKind(message.CreatedAt, DateTimeKind.Utc) })];
    }

    public Task<int> RetryGivenUpAsync(Guid? id, DateTime nextAttemptAt, CancellationToken cancellationToken)
    {
        var givenUp = Messages.Where(message => message.NextAttemptAt == null);
        if (id is { } one)
        {
            givenUp = givenUp.Where(message => message.Id == one);
        }

        return givenUp.ExecuteUpdateAsync(row => row.SetProperty(column => column.Attempts, 0).SetProperty(column => column.NextAttemptAt, (DateTime?)nextAttemptAt), cancellationToken);
    }

    public async Task<bool> RemoveGivenUpAsync(Guid id, CancellationToken cancellationToken) =>
        await Messages.Where(message => message.Id == id && message.NextAttemptAt == null).ExecuteDeleteAsync(cancellationToken) is 1;
}
