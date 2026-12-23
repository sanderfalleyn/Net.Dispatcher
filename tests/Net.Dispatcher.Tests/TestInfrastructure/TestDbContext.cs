using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>
/// The app's DbContext in the tests. It creates the database: Probes for the EF Core tests, Notes for the Dapper and
/// NHibernate tests, which also look at it through this DbContext, and the outbox and inbox of the events for every provider.
/// </summary>
public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public DbSet<Probe> Probes => Set<Probe>();

    public DbSet<Note> Notes => Set<Note>();

    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddDispatcherOutbox().AddDispatcherInbox();
}

public sealed record Probe(Guid Id);

public sealed record Note(string Id);

/// <summary>A scoped service with an id of its own, to tell DI scopes apart.</summary>
public sealed class ScopeMarker
{
    public Guid Id { get; } = Guid.NewGuid();
}
