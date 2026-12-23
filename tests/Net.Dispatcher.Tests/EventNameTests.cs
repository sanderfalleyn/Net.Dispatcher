using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.NamedEventTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>[EventName] and [EventHandlerName]: the names under which events and their handlers are stored and published.</summary>
public sealed class EventNameTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_and_its_handler_are_stored_and_delivered_under_their_own_names()
    {
        var deliveries = new Deliveries();
        await using var app = CreateApp(deliveries);
        await app.Dispatcher.SendAsync(new RenameNote.Command("a"), CancellationToken);
        var row = (await app.OutboxAsync()).Should().ContainSingle().Subject;

        await app.DeliverEventsAsync();

        EventNames.Of(typeof(RenameNote.Renamed)).Should().Be(NoteRenamed);
        EventNames.Of(typeof(RenameNote.RecordRenamed)).Should().Be(Recorder);
        row.EventType.Should().Be(NoteRenamed);
        row.Handler.Should().Be(Recorder);
        deliveries.Of(nameof(RenameNote.RecordRenamed)).Should().Equal("a");
        (await app.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_stored_under_the_old_names_is_still_delivered()
    {
        var deliveries = new Deliveries();
        await using var app = CreateApp(deliveries);
        var receiver = app.Services.GetRequiredService<IEventReceiver>();

        await receiver.ReceiveAsync(new EventEnvelope(Guid.NewGuid(), OldNoteRenamed, """{"Id":"b"}""", UserId: null, UserName: null, Depth: 1), OldRecorder, CancellationToken);
        await app.DeliverEventsAsync();

        deliveries.Of(nameof(RenameNote.RecordRenamed)).Should().Equal("b");
        (await app.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_broker_brings_a_handler_its_events_under_their_old_names_too()
    {
        await using var app = CreateApp(new Deliveries());

        var subscription = app.Services.GetRequiredService<IEventReceiver>().Subscriptions.Should().ContainSingle().Subject;

        subscription.Handler.Should().Be(Recorder);
        subscription.Events.Should().Equal(NoteRenamed, OldNoteRenamed);
        subscription.Aliases.Should().Equal(OldRecorder);
    }

    [Fact]
    public void Names_that_cannot_work_stop_the_app_and_every_problem_is_listed()
    {
        var create = () => TestApp.Create(BadEventNames.Types, (dispatcher, _) => dispatcher.WithEntityFrameworkCore<TestDbContext>().WithEvents());

        create.Should().Throw<InvalidOperationException>()
            .WithMessage("The Dispatcher cannot start:*")
            .WithMessage("*Two events are called \"notes.same\"*")
            .WithMessage("*the name \"notes.*\" has * or #*")
            .WithMessage("*the name \" \" is empty*")
            .WithMessage("*Misnamed is an event handler: name it with [EventHandlerName] instead of [EventName]*")
            .Which.Message.Should().NotContain("+First: the name", "a valid name is no problem");
    }

    private static TestApp CreateApp(Deliveries deliveries) =>
        TestApp.Create(NamedEventTestFeatures.Types, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>().WithEvents();
            dispatcher.Services.AddSingleton(deliveries);
        });
}
