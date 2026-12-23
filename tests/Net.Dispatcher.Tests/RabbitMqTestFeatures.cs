using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>
/// A Command whose event goes through RabbitMQ. The app has one event handler, for two events, so it has one queue
/// bound to both, and SQLite never sees two queues store events at the same time.
/// </summary>
public static class RabbitMqTestFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(RabbitMqTestFeatures));

    public static class AddNote
    {
        [AllowAnonymous]
        public sealed record Command(string Id) : ICommand;

        public sealed record NoteAdded(string Id) : IEvent;

        public sealed record NoteArchived(string Id) : IEvent;

        public sealed class Handler(IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                events.Raise(new NoteAdded(command.Id));
                return Task.CompletedTask;
            }
        }

        public sealed class Archivist(IEvents events, Deliveries deliveries, ICurrentUser user) : IEventHandler<NoteAdded>, IEventHandler<NoteArchived>
        {
            public Task HandleAsync(NoteAdded @event, CancellationToken cancellationToken)
            {
                events.Raise(new NoteArchived(@event.Id));
                deliveries.Record(nameof(NoteAdded), @event.Id, user);
                return Task.CompletedTask;
            }

            public Task HandleAsync(NoteArchived @event, CancellationToken cancellationToken)
            {
                deliveries.Record(nameof(NoteArchived), @event.Id, user);
                return Task.CompletedTask;
            }
        }
    }
}
