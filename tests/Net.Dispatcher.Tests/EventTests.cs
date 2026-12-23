using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.EventTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>WithEvents: events wait in the outbox of the Command's transaction, and are delivered after its commit.</summary>
public sealed class EventTests
{
    private static readonly ClaimsPrincipal ada = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Name, "Ada"), new Claim(ClaimTypes.Role, Users.AdminRole)],
        authenticationType: "Test"));

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_events_of_a_command_wait_in_the_outbox_with_a_row_for_each_handler()
    {
        await using var events = EventApp.Create();

        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        var outbox = await events.App.OutboxAsync();
        outbox.Select(message => message.Handler).Should().BeEquivalentTo(NameOf<AddNote.RecordNoteAdded>(), NameOf<AddNote.ArchiveNote>());
        outbox.Select(message => message.EventId).Distinct().Should().ContainSingle();
        outbox.Should().AllSatisfy(message =>
        {
            message.EventType.Should().Be(NameOf<AddNote.NoteAdded>());
            message.Payload.Should().Be("""{"Id":"a"}""");
            message.Depth.Should().Be(1);
            message.Attempts.Should().Be(0);
            message.NextAttemptAt.Should().Be(events.Clock.UtcNow);
        });
        events.Deliveries.All.Should().BeEmpty();
    }

    [Fact]
    public async Task Delivery_runs_every_handler_and_the_events_they_raise_and_empties_the_outbox()
    {
        await using var events = EventApp.Create();
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(AddNote.RecordNoteAdded)).Should().Equal("a");
        events.Deliveries.Of(nameof(AddNote.ArchiveNote)).Should().Equal("a");
        events.Deliveries.Of(nameof(AddNote.RecordNoteArchived)).Should().Equal("a");
        (await events.NotesAsync()).Should().Equal("a", "a-archived");
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_command_stores_none_of_its_events()
    {
        await using var events = EventApp.Create();

        var send = () => events.App.Dispatcher.SendAsync(new AddNote.Command("a", FailAfterRaising: true), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("The Command failed after raising its event.");
        (await events.App.OutboxAsync()).Should().BeEmpty();
        (await events.NotesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_that_only_reads_cannot_raise_an_event()
    {
        await using var events = EventApp.Create();

        var send = () => events.App.Dispatcher.SendAsync(new ReadAndRaise.Request("a"), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*outside a Command*");
    }

    [Fact]
    public async Task Without_WithEvents_raising_an_event_fails()
    {
        await using var app = TestApp.Create(EventTestFeatures.Types, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>();
            dispatcher.Services.AddSingleton(new Attempts());
        });

        var send = () => app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*call WithEvents()*");
    }

    [Fact]
    public async Task An_event_handler_runs_as_the_user_of_the_command_with_only_the_id_and_the_name()
    {
        await using var events = EventApp.Create(user: ada);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();

        events.Deliveries.All.Where(delivery => delivery.Handler == nameof(AddNote.RecordNoteArchived)).Should().Equal(
            new Delivery(nameof(AddNote.RecordNoteArchived), "a", IsAuthenticated: true, UserId: "user-1", UserName: "Ada", IsAdmin: false));
    }

    [Fact]
    public async Task An_event_handler_of_an_anonymous_command_runs_anonymously()
    {
        await using var events = EventApp.Create();
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();

        events.Deliveries.All.Where(delivery => delivery.Handler == nameof(AddNote.RecordNoteAdded)).Should().Equal(
            new Delivery(nameof(AddNote.RecordNoteAdded), "a", IsAuthenticated: false, UserId: null, UserName: null, IsAdmin: false));
    }

    [Fact]
    public async Task A_failed_handler_is_rolled_back_and_tried_again_later_without_running_the_others_again()
    {
        await using var events = EventApp.Create();
        events.Failures.Fail("a", times: 1);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(AddNote.RecordNoteAdded)).Should().Equal("a");
        events.Deliveries.Of(nameof(AddNote.ArchiveNote)).Should().BeEmpty();
        events.Deliveries.Of(nameof(AddNote.RecordNoteArchived)).Should().BeEmpty();
        (await events.NotesAsync()).Should().Equal("a");
        var failed = (await events.App.OutboxAsync()).Should().ContainSingle().Subject;
        failed.Handler.Should().Be(NameOf<AddNote.ArchiveNote>());
        failed.Attempts.Should().Be(1);
        failed.Error.Should().Be("System.InvalidOperationException: Archiving a failed.");
        failed.NextAttemptAt.Should().Be(events.Clock.UtcNow + TimeSpan.FromSeconds(2));

        events.Clock.Advance(TimeSpan.FromSeconds(2));
        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(AddNote.RecordNoteAdded)).Should().Equal("a");
        events.Deliveries.Of(nameof(AddNote.ArchiveNote)).Should().Equal("a");
        events.Deliveries.Of(nameof(AddNote.RecordNoteArchived)).Should().Equal("a");
        (await events.NotesAsync()).Should().Equal("a", "a-archived");
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_handler_that_keeps_failing_is_given_up_after_MaxAttempts()
    {
        await using var events = EventApp.Create(options =>
        {
            options.MaxAttempts = 3;
            options.RetryDelay = _ => TimeSpan.Zero;
        });
        events.Failures.Fail("a", times: int.MaxValue);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();
        events.Clock.Advance(TimeSpan.FromDays(1));
        await events.App.DeliverEventsAsync();

        var givenUp = (await events.App.OutboxAsync()).Should().ContainSingle().Subject;
        givenUp.Attempts.Should().Be(3);
        givenUp.NextAttemptAt.Should().BeNull();
        givenUp.Error.Should().Be("System.InvalidOperationException: Archiving a failed.");
        events.Deliveries.Of(nameof(AddNote.ArchiveNote)).Should().BeEmpty();
    }

    [Fact]
    public async Task Events_that_raise_each_other_stop_at_MaxDepth()
    {
        await using var events = EventApp.Create(options => options.MaxDepth = 3);
        await events.App.Dispatcher.SendAsync(new StartPing.Command(), CancellationToken);

        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(StartPing.PingAgain)).Should().Equal("1", "2");
        var stopped = (await events.App.OutboxAsync()).Should().ContainSingle().Subject;
        stopped.Payload.Should().Be("""{"Number":3}""");
        stopped.Depth.Should().Be(3);
        stopped.Error.Should().Contain("was raised at depth 4, deeper than MaxDepth (3) allows");
    }

    [Fact]
    public async Task With_a_retrying_strategy_only_the_events_of_the_attempt_that_commits_are_stored()
    {
        await using var events = EventApp.Create(more: (dispatcher, connectionString) =>
            dispatcher.Services.ConfigureDbContext<TestDbContext>(options =>
                options.UseSqlite(connectionString, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryingTestStrategy(dependencies)))));

        await events.App.Dispatcher.SendAsync(new RaiseThenFailTransiently.Command("a", TransientFailures: 1), CancellationToken);

        events.Attempts.Count.Should().Be(2);
        (await events.App.OutboxAsync()).Should().ContainSingle().Which.Handler.Should().Be(NameOf<RaiseThenFailTransiently.RecordRaised>());
    }

    [Fact]
    public async Task With_a_publisher_each_event_is_published_once_instead_of_handled_here()
    {
        await using var events = EventApp.Create(user: ada, more: (dispatcher, _) => dispatcher.WithEventPublisher<RecordingPublisher>());
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
        var row = (await events.App.OutboxAsync()).Should().ContainSingle().Subject;

        await events.App.DeliverEventsAsync();

        row.Handler.Should().BeNull();
        // The trace it carries is for TelemetryTests.
        PublisherOf(events).Published.Select(envelope => envelope with { TraceParent = null }).Should().Equal(new EventEnvelope(row.EventId, NameOf<AddNote.NoteAdded>(), """{"Id":"a"}""", "user-1", "Ada", Depth: 1));
        events.Deliveries.All.Should().BeEmpty();
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_the_publisher_refuses_is_published_again_later()
    {
        await using var events = EventApp.Create(more: (dispatcher, _) => dispatcher.WithEventPublisher<RecordingPublisher>());
        PublisherOf(events).Refusals = 1;
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();

        PublisherOf(events).Published.Should().BeEmpty();
        (await events.App.OutboxAsync()).Should().ContainSingle().Which.Error.Should().Be("System.InvalidOperationException: The broker refused the event.");

        events.Clock.Advance(TimeSpan.FromSeconds(2));
        await events.App.DeliverEventsAsync();

        PublisherOf(events).Published.Should().ContainSingle();
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_received_event_is_stored_once_for_its_handler_and_delivered_as_its_user()
    {
        await using var events = EventApp.Create();
        var receiver = events.App.Services.GetRequiredService<IEventReceiver>();
        var handler = NameOf<AddNote.RecordNoteAdded>();
        var envelope = new EventEnvelope(Guid.NewGuid(), NameOf<AddNote.NoteAdded>(), """{"Id":"b"}""", "user-7", "Bob", Depth: 1);

        await receiver.ReceiveAsync(envelope, handler, CancellationToken);
        await receiver.ReceiveAsync(envelope, handler, CancellationToken);
        var stored = await events.App.OutboxAsync();
        await events.App.DeliverEventsAsync();

        receiver.Subscriptions.Single(subscription => subscription.Handler == handler).Events.Should().Equal(NameOf<AddNote.NoteAdded>());
        stored.Should().ContainSingle().Which.EventId.Should().Be(envelope.EventId);
        events.Deliveries.All.Should().Equal(new Delivery(nameof(AddNote.RecordNoteAdded), "b", IsAuthenticated: true, UserId: "user-7", UserName: "Bob", IsAdmin: false));
    }

    [Fact]
    public async Task The_background_service_delivers_the_events_of_a_commit_without_waiting_for_the_polling_interval()
    {
        await using var events = EventApp.Create(options => options.PollingInterval = TimeSpan.FromHours(1));
        await events.App.StartHostedServicesAsync();

        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await Eventually.HoldsAsync(() => events.Deliveries.Of(nameof(AddNote.RecordNoteArchived)) is ["a"], "the event handler of NoteArchived ran");
    }

    [Fact]
    public async Task Without_an_outbox_the_app_refuses_to_start()
    {
        await using var app = TestApp.Create(EventTestFeatures.Types, (dispatcher, _) =>
        {
            dispatcher.WithEvents();
            EventApp.AddEventServices(dispatcher.Services, new TestClock(), new Deliveries(), new FailurePlan(), new Attempts());
        });

        var start = app.StartHostedServicesAsync;

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("Events need an outbox*");
    }

    [Fact]
    public void WithEvents_comes_once_and_before_a_publisher_and_checks_its_options()
    {
        var builder = new ServiceCollection().AddDispatcher(EventTestFeatures.Types);

        var publisherFirst = () => builder.WithEventPublisher<RecordingPublisher>();
        var noBatch = () => builder.WithEvents(options => options.BatchSize = 0);

        publisherFirst.Should().Throw<InvalidOperationException>().WithMessage("Call WithEvents()*");
        noBatch.Should().Throw<ArgumentException>().WithMessage("BatchSize must be at least 1.*");
        builder.WithEvents();
        builder.Invoking(dispatcher => dispatcher.WithEvents()).Should().Throw<InvalidOperationException>().WithMessage("WithEvents was called already.");
    }

    private static string NameOf<T>() => EventNames.Of(typeof(T));

    private static RecordingPublisher PublisherOf(EventApp events) => (RecordingPublisher)events.App.Services.GetRequiredService<IEventPublisher>();
}
