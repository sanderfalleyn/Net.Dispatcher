using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>An event and an event handler with names of their own, and the names they had before as aliases.</summary>
public static class NamedEventTestFeatures
{
    public const string NoteRenamed = "notes.renamed";
    public const string OldNoteRenamed = "Old.Notes.NoteRenamed";
    public const string Recorder = "notes.record-renamed";
    public const string OldRecorder = "Old.Notes.RecordRenamed";

    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(NamedEventTestFeatures));

    public static class RenameNote
    {
        [AllowAnonymous]
        public sealed record Command(string Id) : ICommand;

        [EventName(NoteRenamed, Aliases = [OldNoteRenamed])]
        public sealed record Renamed(string Id) : IEvent;

        public sealed class Handler(IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                events.Raise(new Renamed(command.Id));
                return Task.CompletedTask;
            }
        }

        [EventHandlerName(Recorder, Aliases = [OldRecorder])]
        public sealed class RecordRenamed(Deliveries deliveries, ICurrentUser user) : IEventHandler<Renamed>
        {
            public Task HandleAsync(Renamed @event, CancellationToken cancellationToken)
            {
                deliveries.Record(nameof(RecordRenamed), @event.Id, user);
                return Task.CompletedTask;
            }
        }
    }
}

/// <summary>Names that WithEvents refuses: each type breaks one rule.</summary>
public static class BadEventNames
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(BadEventNames));

    [EventName("notes.same")]
    public sealed record First : IEvent;

    [EventName("notes.same")]
    public sealed record Second : IEvent;

    [EventName("notes.*")]
    public sealed record Wildcard : IEvent;

    [EventName(" ")]
    public sealed record Blank : IEvent;

    [EventName("notes.handler")]
    public sealed class Misnamed : IEventHandler<First>
    {
        public Task HandleAsync(First @event, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
