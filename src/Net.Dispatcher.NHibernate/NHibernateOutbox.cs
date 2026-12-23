using NHibernate;
using NHibernate.Cfg;
using NHibernate.Linq;
using NHibernate.Mapping.ByCode;

namespace Net.Dispatcher;

/// <summary>Maps the outbox of the Dispatcher's events in the app's NHibernate configuration.</summary>
public static class OutboxConfigurationExtensions
{
    /// <summary>
    /// Maps the table in which WithEvents stores the events of a Command, in its transaction: call it before
    /// <c>BuildSessionFactory</c>, and create the table with the script in the README. SchemaUpdate can create it in SQL
    /// Server and SQLite; in PostgreSQL and MySQL, its column types do not fit the times and the payload.
    /// </summary>
    /// <param name="configuration">The app's NHibernate configuration.</param>
    /// <param name="table">The name of the table.</param>
    /// <returns><paramref name="configuration"/>.</returns>
    public static Configuration AddDispatcherOutbox(this Configuration configuration, string table = "DispatcherOutbox")
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        var mapper = new ModelMapper();
        mapper.Class<NHibernateOutboxRow>(map =>
        {
            map.Table(table);
            map.Lazy(false);
            map.Id(row => row.Id, id => id.Generator(Generators.Assigned));
            map.Property(row => row.EventId, property => property.NotNullable(true));
            map.Property(row => row.EventType, property =>
            {
                property.NotNullable(true);
                property.Length(500);
            });
            map.Property(row => row.Payload, property =>
            {
                property.NotNullable(true);
                property.Type(NHibernateUtil.StringClob);
            });
            map.Property(row => row.Handler, property => property.Length(500));
            map.Property(row => row.UserId, property => property.Length(450));
            map.Property(row => row.UserName, property => property.Length(256));
            map.Property(row => row.Depth, property => property.NotNullable(true));
            map.Property(row => row.CreatedAt, property => property.NotNullable(true));
            map.Property(row => row.Attempts, property => property.NotNullable(true));
            map.Property(row => row.NextAttemptAt, property => property.Index($"IX_{table}_NextAttemptAt"));
            map.Property(row => row.Error, property => property.Length(2000));
            map.Property(row => row.TraceParent, property => property.Length(100));
        });
        configuration.AddMapping(mapper.CompileMappingFor([typeof(NHibernateOutboxRow)]));
        return configuration;
    }

    /// <summary>
    /// Maps the inbox, next to the outbox: only for an app that gets its events from a message broker, such as with
    /// WithRabbitMq. It lets the Dispatcher recognize an event that the broker brings again after its handler ran. Call it
    /// before <c>BuildSessionFactory</c>, and create the table with the script in the README, or in SQL Server and SQLite with
    /// SchemaUpdate.
    /// </summary>
    /// <param name="configuration">The app's NHibernate configuration.</param>
    /// <param name="table">The name of the table.</param>
    /// <returns><paramref name="configuration"/>.</returns>
    public static Configuration AddDispatcherInbox(this Configuration configuration, string table = "DispatcherInbox")
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        var mapper = new ModelMapper();
        mapper.Class<NHibernateInboxRow>(map =>
        {
            map.Table(table);
            map.Lazy(false);
            map.ComposedId(id =>
            {
                id.Property(row => row.EventId);
                id.Property(row => row.Handler, property => property.Length(400));
            });
            map.Property(row => row.ReceivedAt, property =>
            {
                property.NotNullable(true);
                property.Index($"IX_{table}_ReceivedAt");
            });
        });
        configuration.AddMapping(mapper.CompileMappingFor([typeof(NHibernateInboxRow)]));
        return configuration;
    }
}

/// <summary>A row of the inbox: an event that a broker brought for a handler. NHibernate compares rows by their composite key.</summary>
internal sealed class NHibernateInboxRow : IEquatable<NHibernateInboxRow>
{
    public Guid EventId { get; set; }

    public string Handler { get; set; } = "";

    public DateTime ReceivedAt { get; set; }

    public bool Equals(NHibernateInboxRow? other) => other is not null && other.EventId == EventId && other.Handler == Handler;

    public override bool Equals(object? obj) => Equals(obj as NHibernateInboxRow);

    public override int GetHashCode() => HashCode.Combine(EventId, Handler);
}

/// <summary>A row of the outbox as NHibernate maps it: <see cref="OutboxMessage"/> is a record without setters.</summary>
internal sealed class NHibernateOutboxRow
{
    public Guid Id { get; set; }

    public Guid EventId { get; set; }

    public string EventType { get; set; } = "";

    public string Payload { get; set; } = "";

    public string? Handler { get; set; }

    public string? UserId { get; set; }

    public string? UserName { get; set; }

    public int Depth { get; set; }

    public DateTime CreatedAt { get; set; }

    public int Attempts { get; set; }

    public DateTime? NextAttemptAt { get; set; }

    public string? Error { get; set; }

    public string? TraceParent { get; set; }

    public static NHibernateOutboxRow From(OutboxMessage message) =>
        new()
        {
            Id = message.Id,
            EventId = message.EventId,
            EventType = message.EventType,
            Payload = message.Payload,
            Handler = message.Handler,
            UserId = message.UserId,
            UserName = message.UserName,
            Depth = message.Depth,
            CreatedAt = message.CreatedAt,
            Attempts = message.Attempts,
            NextAttemptAt = message.NextAttemptAt,
            Error = message.Error,
            TraceParent = message.TraceParent,
        };

    public OutboxMessage ToMessage() =>
        new(
            Id, EventId, EventType, Payload, Handler, UserId, UserName, Depth, DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc), Attempts,
            NextAttemptAt is { } next ? DateTime.SpecifyKind(next, DateTimeKind.Utc) : null, Error)
        {
            TraceParent = TraceParent,
        };
}

/// <summary>The outbox in the session: rows are saved with the changes of the Command, when the Dispatcher flushes.</summary>
internal sealed class NHibernateOutbox(ISession session) : IOutbox
{
    private static readonly string row = typeof(NHibernateOutboxRow).FullName!;
    private static readonly string inboxRow = typeof(NHibernateInboxRow).FullName!;

    public bool RemembersReceived => session.SessionFactory.GetClassMetadata(typeof(NHibernateInboxRow)) is not null;

    public async Task AddAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        foreach (var message in messages)
        {
            await session.SaveAsync(NHibernateOutboxRow.From(message), cancellationToken);
        }
    }

    public Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken) =>
        session.Query<NHibernateOutboxRow>().AnyAsync(message => message.EventId == eventId && message.Handler == handler, cancellationToken);

    public Task<bool> HasReceivedAsync(Guid eventId, string handler, CancellationToken cancellationToken) =>
        RemembersReceived
            ? session.Query<NHibernateInboxRow>().AnyAsync(received => received.EventId == eventId && received.Handler == handler, cancellationToken)
            : ContainsAsync(eventId, handler, cancellationToken);

    public async Task<bool> ReceiveAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        if (await HasReceivedAsync(message.EventId, message.Handler!, cancellationToken)) return false;

        if (RemembersReceived)
        {
            // When two copies arrive at the same time, the key lets one of them commit; the broker brings the other again.
            await session.SaveAsync(new NHibernateInboxRow { EventId = message.EventId, Handler = message.Handler!, ReceivedAt = message.CreatedAt }, cancellationToken);
        }

        await AddAsync([message], cancellationToken);
        return true;
    }

    public async Task<int> ForgetReceivedAsync(DateTime before, CancellationToken cancellationToken)
    {
        if (!RemembersReceived) return 0;

        return await InTransactionAsync(() => session.CreateQuery($"delete from {inboxRow} where ReceivedAt < :before")
            .SetParameter("before", before, NHibernateUtil.DateTime)
            .ExecuteUpdateAsync(cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int count, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken) =>
        InTransactionAsync<IReadOnlyList<OutboxMessage>>(async () =>
        {
            var due = await session.Query<NHibernateOutboxRow>()
                .Where(message => message.NextAttemptAt <= now)
                .OrderBy(message => message.NextAttemptAt)
                .Take(count)
                .ToListAsync(cancellationToken);

            // The updates below make the loaded rows stale: nothing may flush them.
            foreach (var dueRow in due)
            {
                await session.EvictAsync(dueRow, cancellationToken);
            }

            var claimed = new List<OutboxMessage>();
            foreach (var message in due.Select(dueRow => dueRow.ToMessage()))
            {
                // Another instance that claimed it first counted the attempt already.
                var updated = await session.CreateQuery($"update {row} set Attempts = :attempts, NextAttemptAt = :lockedUntil where Id = :id and Attempts = :seen")
                    .SetParameter("attempts", message.Attempts + 1)
                    .SetParameter("lockedUntil", lockedUntil, NHibernateUtil.DateTime)
                    .SetParameter("id", message.Id)
                    .SetParameter("seen", message.Attempts)
                    .ExecuteUpdateAsync(cancellationToken);
                if (updated is 1)
                {
                    claimed.Add(message with { Attempts = message.Attempts + 1, NextAttemptAt = lockedUntil });
                }
            }

            return claimed;
        }, cancellationToken);

    public async Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken) =>
        await InTransactionAsync(() => session.CreateQuery($"delete from {row} where Id = :id")
            .SetParameter("id", id)
            .ExecuteUpdateAsync(cancellationToken), cancellationToken) is 1;

    public Task FailAsync(Guid id, string error, DateTime? nextAttemptAt, CancellationToken cancellationToken) =>
        InTransactionAsync(() => session.CreateQuery($"update {row} set Error = :error, NextAttemptAt = :next where Id = :id")
            .SetParameter("error", error)
            .SetParameter("next", nextAttemptAt, NHibernateUtil.DateTime)
            .SetParameter("id", id)
            .ExecuteUpdateAsync(cancellationToken), cancellationToken);

    public Task ReleaseAsync(OutboxMessage message, DateTime nextAttemptAt, CancellationToken cancellationToken) =>
        InTransactionAsync(() => session.CreateQuery($"update {row} set Attempts = :attempts, NextAttemptAt = :next where Id = :id and Attempts = :seen")
            .SetParameter("attempts", message.Attempts - 1)
            .SetParameter("next", nextAttemptAt, NHibernateUtil.DateTime)
            .SetParameter("id", message.Id)
            .SetParameter("seen", message.Attempts)
            .ExecuteUpdateAsync(cancellationToken), cancellationToken);

    public async Task<OutboxStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var rows = session.Query<NHibernateOutboxRow>();
        var waiting = await rows.CountAsync(message => message.NextAttemptAt != null, cancellationToken);
        var givenUp = await rows.CountAsync(message => message.NextAttemptAt == null, cancellationToken);
        var next = await rows
            .Where(message => message.NextAttemptAt != null)
            .OrderBy(message => message.NextAttemptAt)
            .Select(message => message.NextAttemptAt)
            .FirstOrDefaultAsync(cancellationToken);
        return new OutboxStatus(waiting, next is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, givenUp);
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetGivenUpAsync(int count, CancellationToken cancellationToken)
    {
        var givenUp = await session.Query<NHibernateOutboxRow>()
            .Where(message => message.NextAttemptAt == null)
            .OrderBy(message => message.CreatedAt)
            .Take(count)
            .ToListAsync(cancellationToken);
        return [.. givenUp.Select(message => message.ToMessage())];
    }

    public Task<int> RetryGivenUpAsync(Guid? id, DateTime nextAttemptAt, CancellationToken cancellationToken) =>
        InTransactionAsync(() =>
        {
            var update = session.CreateQuery($"update {row} set Attempts = 0, NextAttemptAt = :next where NextAttemptAt is null{(id is null ? "" : " and Id = :id")}")
                .SetParameter("next", nextAttemptAt, NHibernateUtil.DateTime);
            if (id is { } one)
            {
                update.SetParameter("id", one);
            }

            return update.ExecuteUpdateAsync(cancellationToken);
        }, cancellationToken);

    public async Task<bool> RemoveGivenUpAsync(Guid id, CancellationToken cancellationToken) =>
        await InTransactionAsync(() => session.CreateQuery($"delete from {row} where Id = :id and NextAttemptAt is null")
            .SetParameter("id", id)
            .ExecuteUpdateAsync(cancellationToken), cancellationToken) is 1;

    // The delivery claims rows and records failures outside a Command; in an event handler, it removes its row inside one.
    private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        if (session.GetCurrentTransaction() is { IsActive: true }) return await work();

        using var transaction = session.BeginTransaction();
        var result = await work();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
