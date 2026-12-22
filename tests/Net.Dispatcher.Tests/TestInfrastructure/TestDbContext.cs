using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>The app's DbContext in the tests: one table that the pipeline tests write to.</summary>
public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public DbSet<Probe> Probes => Set<Probe>();
}

public sealed record Probe(Guid Id);

/// <summary>A scoped service with an id of its own, to tell DI scopes apart.</summary>
public sealed class ScopeMarker
{
    public Guid Id { get; } = Guid.NewGuid();
}
