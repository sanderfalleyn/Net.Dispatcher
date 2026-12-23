using Dapper;
using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;
using NHibernate;

namespace Net.Dispatcher.Tests;

/// <summary>
/// For each transaction provider, a Command that adds a Note and raises <see cref="NoteAdded"/>, and an event handler that
/// adds a Note of its own through the same provider.
/// </summary>
public static class ProviderEventTestFeatures
{
    public sealed record NoteAdded(string Id) : IEvent;

    public static IEnumerable<Type> TypesOf(string provider) => provider switch
    {
        "EntityFrameworkCore" => FeatureTypes.NestedIn(typeof(OnEntityFrameworkCore)),
        "Dapper" => FeatureTypes.NestedIn(typeof(OnDapper)),
        "NHibernate" => FeatureTypes.NestedIn(typeof(OnNHibernate)),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "No such provider."),
    };

    public static class OnEntityFrameworkCore
    {
        [AllowAnonymous]
        public sealed record Command(string Id, bool Fail = false) : ICommand;

        public sealed class Handler(TestDbContext db, IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                db.Notes.Add(new Note(command.Id));
                events.Raise(new NoteAdded(command.Id));
                if (command.Fail) throw new InvalidOperationException("The Command failed.");

                return Task.CompletedTask;
            }
        }

        public sealed class AddHandledNote(TestDbContext db) : IEventHandler<NoteAdded>
        {
            public Task HandleAsync(NoteAdded @event, CancellationToken cancellationToken)
            {
                db.Notes.Add(new Note($"{@event.Id}-handled"));
                return Task.CompletedTask;
            }
        }
    }

    public static class OnDapper
    {
        [AllowAnonymous]
        public sealed record Command(string Id, bool Fail = false) : ICommand;

        public sealed class Handler(DbSession session, IEvents events) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                await InsertNoteAsync(session, command.Id, cancellationToken);
                events.Raise(new NoteAdded(command.Id));
                if (command.Fail) throw new InvalidOperationException("The Command failed.");
            }
        }

        public sealed class AddHandledNote(DbSession session) : IEventHandler<NoteAdded>
        {
            public Task HandleAsync(NoteAdded @event, CancellationToken cancellationToken) =>
                InsertNoteAsync(session, $"{@event.Id}-handled", cancellationToken);
        }

        private static Task InsertNoteAsync(DbSession session, string id, CancellationToken cancellationToken) =>
            session.Connection.ExecuteAsync(new CommandDefinition("INSERT INTO Notes (Id) VALUES (@Id)", new { Id = id }, session.Transaction, cancellationToken: cancellationToken));
    }

    public static class OnNHibernate
    {
        [AllowAnonymous]
        public sealed record Command(string Id, bool Fail = false) : ICommand;

        public sealed class Handler(ISession session, IEvents events) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                await session.SaveAsync(new NoteRow { Id = command.Id }, cancellationToken);
                events.Raise(new NoteAdded(command.Id));
                if (command.Fail) throw new InvalidOperationException("The Command failed.");
            }
        }

        public sealed class AddHandledNote(ISession session) : IEventHandler<NoteAdded>
        {
            public Task HandleAsync(NoteAdded @event, CancellationToken cancellationToken) =>
                session.SaveAsync(new NoteRow { Id = $"{@event.Id}-handled" }, cancellationToken);
        }
    }
}
