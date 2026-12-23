using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher;

/// <summary>Maps the handled Commands of WithIdempotency in the app's DbContext.</summary>
public static class IdempotencyModelBuilderExtensions
{
    /// <summary>
    /// Maps <see cref="HandledCommand"/> to <paramref name="table"/>, the table in which WithIdempotency remembers which
    /// Commands were handled: call it in <c>OnModelCreating</c>, and add a migration.
    /// </summary>
    /// <param name="modelBuilder">The model of the DbContext.</param>
    /// <param name="table">The name of the table.</param>
    /// <returns><paramref name="modelBuilder"/>.</returns>
    public static ModelBuilder AddDispatcherIdempotency(this ModelBuilder modelBuilder, string table = "DispatcherHandledCommands")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        modelBuilder.Entity<HandledCommand>(entity =>
        {
            // What ToTable does, without a dependency on EF Core Relational.
            entity.HasAnnotation("Relational:TableName", table);
            entity.HasKey(command => command.Id);
            entity.Property(command => command.Id).HasMaxLength(64).ValueGeneratedNever();
            entity.Property(command => command.RequestHash).HasMaxLength(64);
            entity.HasIndex(command => command.HandledAt);
        });
        return modelBuilder;
    }
}

/// <summary>The handled Commands in the DbContext: added to the changes of the Command, and saved with them.</summary>
internal sealed class EntityFrameworkCoreIdempotencyStore<TDbContext>(TDbContext db) : IIdempotencyStore
    where TDbContext : DbContext
{
    private DbSet<HandledCommand> Commands =>
        db.Model.FindEntityType(typeof(HandledCommand)) is not null
            ? db.Set<HandledCommand>()
            : throw new InvalidOperationException($"{typeof(TDbContext).Name} has no table for WithIdempotency: call modelBuilder.AddDispatcherIdempotency() in its OnModelCreating, and add a migration.");

    public Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken) =>
        Commands.AsNoTracking().FirstOrDefaultAsync(command => command.Id == id, cancellationToken);

    public Task AddAsync(HandledCommand command, CancellationToken cancellationToken)
    {
        Commands.Add(command);
        return Task.CompletedTask;
    }

    public Task<int> ForgetAsync(DateTime before, CancellationToken cancellationToken) =>
        Commands.Where(command => command.HandledAt < before).ExecuteDeleteAsync(cancellationToken);
}
