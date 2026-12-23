using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>Features that raise events, and the event handlers of the app, on EF Core.</summary>
public static class EventTestFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(EventTestFeatures));

    public static class AddNote
    {
        [AllowAnonymous]
        public sealed record Command(string Id, bool FailAfterRaising = false) : ICommand;

        public sealed record NoteAdded(string Id) : IEvent;

        public sealed record NoteArchived(string Id) : IEvent;

        public sealed class Handler(TestDbContext db, IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                db.Notes.Add(new Note(command.Id));
                events.Raise(new NoteAdded(command.Id));
                if (command.FailAfterRaising) throw new InvalidOperationException("The Command failed after raising its event.");

                return Task.CompletedTask;
            }
        }

        public sealed class RecordNoteAdded(Deliveries deliveries, ICurrentUser user) : IEventHandler<NoteAdded>
        {
            public Task HandleAsync(NoteAdded @event, CancellationToken cancellationToken)
            {
                deliveries.Record(nameof(RecordNoteAdded), @event.Id, user);
                return Task.CompletedTask;
            }
        }

        /// <summary>Changes data and raises an event of its own; fails as often as the <see cref="FailurePlan"/> says.</summary>
        public sealed class ArchiveNote(TestDbContext db, IEvents events, FailurePlan failures, Deliveries deliveries, ICurrentUser user) : IEventHandler<NoteAdded>
        {
            public Task HandleAsync(NoteAdded @event, CancellationToken cancellationToken)
            {
                db.Notes.Add(new Note($"{@event.Id}-archived"));
                events.Raise(new NoteArchived(@event.Id));
                if (failures.ShouldFail(@event.Id)) throw new InvalidOperationException($"Archiving {@event.Id} failed.");

                deliveries.Record(nameof(ArchiveNote), @event.Id, user);
                return Task.CompletedTask;
            }
        }

        public sealed class RecordNoteArchived(Deliveries deliveries, ICurrentUser user) : IEventHandler<NoteArchived>
        {
            public Task HandleAsync(NoteArchived @event, CancellationToken cancellationToken)
            {
                deliveries.Record(nameof(RecordNoteArchived), @event.Id, user);
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>Raises an event with a delay, whose handler records the event as <see cref="ICurrentEvent"/> tells it.</summary>
    public static class RemindLater
    {
        [AllowAnonymous]
        public sealed record Command(string Id, TimeSpan After) : ICommand;

        public sealed record Reminder(string Id) : IEvent;

        public sealed class Handler(IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                events.Raise(new Reminder(command.Id), command.After);
                return Task.CompletedTask;
            }
        }

        public sealed class Remind(ICurrentEvent current, FailurePlan failures, Deliveries deliveries, ICurrentUser user) : IEventHandler<Reminder>
        {
            public Task HandleAsync(Reminder @event, CancellationToken cancellationToken)
            {
                deliveries.Record(nameof(Remind), $"{current.Id} attempt {current.Attempt}", user);
                if (failures.ShouldFail(@event.Id)) throw new InvalidOperationException("Reminding failed.");

                return Task.CompletedTask;
            }
        }
    }

    /// <summary>Raises an event whose handler does what the test says, such as wait.</summary>
    public static class DoWork
    {
        [AllowAnonymous]
        public sealed record Command(string Id) : ICommand;

        public sealed record WorkAsked(string Id) : IEvent;

        public sealed class Handler(IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                events.Raise(new WorkAsked(command.Id));
                return Task.CompletedTask;
            }
        }

        [EventHandlerName("work", Aliases = ["old-work"])]
        public sealed class Worker(ICurrentEvent current, FailurePlan failures, Deliveries deliveries, ICurrentUser user) : IEventHandler<WorkAsked>
        {
            public async Task HandleAsync(WorkAsked @event, CancellationToken cancellationToken)
            {
                await failures.Work(@event.Id, current.Attempt, cancellationToken);
                deliveries.Record(nameof(Worker), @event.Id, user);
            }
        }
    }

    /// <summary>A Request that only reads, and raises an event anyway.</summary>
    public static class ReadAndRaise
    {
        [AllowAnonymous]
        public sealed record Request(string Id) : IRequest<bool>;

        public sealed class Handler(IEvents events) : IRequestHandler<Request, bool>
        {
            public Task<bool> HandleAsync(Request request, CancellationToken cancellationToken)
            {
                events.Raise(new AddNote.NoteAdded(request.Id));
                return Task.FromResult(true);
            }
        }
    }

    /// <summary>An event whose handler raises it again, without end.</summary>
    public static class StartPing
    {
        [AllowAnonymous]
        public sealed record Command : ICommand;

        public sealed record Ping(int Number) : IEvent;

        public sealed class Handler(IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                events.Raise(new Ping(1));
                return Task.CompletedTask;
            }
        }

        public sealed class PingAgain(IEvents events, Deliveries deliveries, ICurrentUser user) : IEventHandler<Ping>
        {
            public Task HandleAsync(Ping @event, CancellationToken cancellationToken)
            {
                events.Raise(new Ping(@event.Number + 1));
                deliveries.Record(nameof(PingAgain), @event.Number.ToString(CultureInfo.InvariantCulture), user);
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>Raises an event, then fails with a transient failure as often as the Command says.</summary>
    public static class RaiseThenFailTransiently
    {
        [AllowAnonymous]
        public sealed record Command(string Id, int TransientFailures) : ICommand;

        public sealed record Raised(string Id) : IEvent;

        public sealed class Handler(IEvents events, Attempts attempts) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                attempts.Count++;
                events.Raise(new Raised(command.Id));
                if (attempts.Count <= command.TransientFailures) throw new TransientTestException();

                return Task.CompletedTask;
            }
        }

        public sealed class RecordRaised(Deliveries deliveries, ICurrentUser user) : IEventHandler<Raised>
        {
            public Task HandleAsync(Raised @event, CancellationToken cancellationToken)
            {
                deliveries.Record(nameof(RecordRaised), @event.Id, user);
                return Task.CompletedTask;
            }
        }
    }
}
