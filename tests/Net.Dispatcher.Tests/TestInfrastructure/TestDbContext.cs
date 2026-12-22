using Microsoft.EntityFrameworkCore;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>The app's DbContext in the tests: one table that the pipeline tests write to.</summary>
public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public DbSet<Probe> Probes => Set<Probe>();
}

public sealed record Probe(Guid Id);
