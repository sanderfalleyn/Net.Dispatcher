using NHibernate;
using NHibernate.Cfg;
using NHibernate.Linq;
using NHibernate.Mapping.ByCode;

namespace Net.Dispatcher;

/// <summary>Maps the handled Commands of WithIdempotency in the app's NHibernate configuration.</summary>
public static class IdempotencyConfigurationExtensions
{
    /// <summary>
    /// Maps the table in which WithIdempotency remembers which Commands were handled: call it before
    /// <c>BuildSessionFactory</c>, and create the table with the script in the README, or in SQL Server and SQLite with SchemaUpdate.
    /// </summary>
    /// <param name="configuration">The app's NHibernate configuration.</param>
    /// <param name="table">The name of the table.</param>
    /// <returns><paramref name="configuration"/>.</returns>
    public static Configuration AddDispatcherIdempotency(this Configuration configuration, string table = "DispatcherHandledCommands")
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        var mapper = new ModelMapper();
        mapper.Class<NHibernateHandledCommandRow>(map =>
        {
            map.Table(table);
            map.Lazy(false);
            map.Id(row => row.Id, id =>
            {
                id.Generator(Generators.Assigned);
                id.Length(64);
            });
            map.Property(row => row.RequestHash, property =>
            {
                property.NotNullable(true);
                property.Length(64);
            });
            map.Property(row => row.Response, property => property.Type(NHibernateUtil.StringClob));
            map.Property(row => row.HandledAt, property =>
            {
                property.NotNullable(true);
                property.Index($"IX_{table}_HandledAt");
            });
        });
        configuration.AddMapping(mapper.CompileMappingFor([typeof(NHibernateHandledCommandRow)]));
        return configuration;
    }
}

/// <summary>A handled Command as NHibernate maps it: <see cref="HandledCommand"/> is a record without setters.</summary>
internal sealed class NHibernateHandledCommandRow
{
    public string Id { get; set; } = "";

    public string RequestHash { get; set; } = "";

    public string? Response { get; set; }

    public DateTime HandledAt { get; set; }
}

/// <summary>The handled Commands in the session: saved with the changes of the Command, when the Dispatcher flushes.</summary>
internal sealed class NHibernateIdempotencyStore(ISession session) : IIdempotencyStore
{
    public async Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken)
    {
        if (session.SessionFactory.GetClassMetadata(typeof(NHibernateHandledCommandRow)) is null) throw new InvalidOperationException("The session factory maps no table for WithIdempotency: call configuration.AddDispatcherIdempotency() before BuildSessionFactory, and create the table.");

        var row = await session.Query<NHibernateHandledCommandRow>().FirstOrDefaultAsync(command => command.Id == id, cancellationToken);
        return row is null ? null : new HandledCommand(row.Id, row.RequestHash, row.Response, DateTime.SpecifyKind(row.HandledAt, DateTimeKind.Utc));
    }

    public Task AddAsync(HandledCommand command, CancellationToken cancellationToken) =>
        session.SaveAsync(
            new NHibernateHandledCommandRow { Id = command.Id, RequestHash = command.RequestHash, Response = command.Response, HandledAt = command.HandledAt },
            cancellationToken);

    public async Task<int> ForgetAsync(DateTime before, CancellationToken cancellationToken)
    {
        using var transaction = session.BeginTransaction();
        var forgotten = await session.CreateQuery($"delete from {typeof(NHibernateHandledCommandRow).FullName} where HandledAt < :before")
            .SetParameter("before", before, NHibernateUtil.DateTime)
            .ExecuteUpdateAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return forgotten;
    }
}
