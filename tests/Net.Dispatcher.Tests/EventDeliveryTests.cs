using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Net.Dispatcher.Tests.TestInfrastructure;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Net.Dispatcher.Tests.EventTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>When and how often an event is delivered: with a delay, once although a broker brings it twice, and what its handler knows of it.</summary>
public sealed class EventDeliveryTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_raised_with_a_delay_waits_in_the_outbox_until_it_has_passed()
    {
        await using var events = EventApp.Create();
        await events.App.Dispatcher.SendAsync(new RemindLater.Command("a", TimeSpan.FromHours(1)), CancellationToken);
        var stored = (await events.App.OutboxAsync()).Should().ContainSingle().Subject;

        events.Clock.Advance(TimeSpan.FromMinutes(59));
        await events.App.DeliverEventsAsync();
        var tooSoon = events.Deliveries.All;
        events.Clock.Advance(TimeSpan.FromMinutes(1));
        await events.App.DeliverEventsAsync();

        stored.NextAttemptAt.Should().Be(stored.CreatedAt + TimeSpan.FromHours(1));
        tooSoon.Should().BeEmpty();
        events.Deliveries.Of(nameof(RemindLater.Remind)).Should().ContainSingle();
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(long.MaxValue)]
    public async Task A_delay_that_is_negative_or_too_long_fails_the_command(long ticks)
    {
        await using var events = EventApp.Create();

        var send = () => events.App.Dispatcher.SendAsync(new RemindLater.Command("a", TimeSpan.FromTicks(ticks)), CancellationToken);

        await send.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_handler_knows_the_id_of_the_event_and_which_attempt_this_is()
    {
        await using var events = EventApp.Create();
        events.Failures.Fail("a", times: 1);
        await events.App.Dispatcher.SendAsync(new RemindLater.Command("a", TimeSpan.Zero), CancellationToken);
        var eventId = (await events.App.OutboxAsync()).Single().EventId;

        await events.App.DeliverEventsAsync();
        events.Clock.Advance(TimeSpan.FromSeconds(2));
        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(RemindLater.Remind)).Should().Equal($"{eventId} attempt 1", $"{eventId} attempt 2");
    }

    [Fact]
    public async Task Outside_an_event_handler_there_is_no_current_event()
    {
        await using var events = EventApp.Create();
        await using var scope = events.App.Services.CreateAsyncScope();

        var id = () => scope.ServiceProvider.GetRequiredService<ICurrentEvent>().Id;

        id.Should().Throw<InvalidOperationException>().WithMessage("There is no current event*");
    }

    [Fact]
    public async Task A_received_event_is_forgotten_after_RememberReceivedFor()
    {
        await using var events = EventApp.Create(options => options.RememberReceivedFor = TimeSpan.FromDays(2));
        var receiver = events.App.Services.GetRequiredService<IEventReceiver>();
        var handler = EventNames.Of(typeof(AddNote.RecordNoteAdded));
        var first = Envelope("first");
        await receiver.ReceiveAsync(first, handler, CancellationToken);
        await events.App.DeliverEventsAsync();

        // Every event that arrives cleans up the inbox, at most once an hour.
        events.Clock.Advance(TimeSpan.FromDays(1));
        await receiver.ReceiveAsync(Envelope("second"), handler, CancellationToken);
        await receiver.ReceiveAsync(first, handler, CancellationToken);
        await events.App.DeliverEventsAsync();
        var afterOneDay = events.Deliveries.Of(nameof(AddNote.RecordNoteAdded));
        events.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        await receiver.ReceiveAsync(Envelope("third"), handler, CancellationToken);
        await receiver.ReceiveAsync(first, handler, CancellationToken);
        await events.App.DeliverEventsAsync();

        afterOneDay.Should().Equal("first", "second");
        events.Deliveries.Of(nameof(AddNote.RecordNoteAdded)).Should().BeEquivalentTo("first", "second", "third", "first");
    }

    [Fact]
    public async Task Without_an_inbox_an_event_is_only_recognized_while_it_waits()
    {
        var clock = new TestClock();
        await using var app = TestApp.Create(EventTestFeatures.Types, (dispatcher, connectionString) =>
        {
            dispatcher.Services.AddDbContext<OutboxOnlyDbContext>(options => options.UseSqlite(connectionString));
            dispatcher.WithEntityFrameworkCore<OutboxOnlyDbContext>().WithEvents();
            EventApp.AddEventServices(dispatcher.Services, clock, new Deliveries(), new FailurePlan(), new Attempts());
        });
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OutboxOnlyDbContext>();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
        var now = clock.UtcNow;
        var message = new OutboxMessage(Guid.NewGuid(), Guid.NewGuid(), "event", "{}", "handler", UserId: null, UserName: null, Depth: 1, now, Attempts: 0, now, Error: null);

        var first = await outbox.ReceiveAsync(message, CancellationToken);
        await db.SaveChangesAsync(CancellationToken);
        var waiting = await outbox.ReceiveAsync(message with { Id = Guid.NewGuid() }, CancellationToken);
        await outbox.RemoveAsync(message.Id, CancellationToken);
        var handled = await outbox.ReceiveAsync(message with { Id = Guid.NewGuid() }, CancellationToken);

        outbox.RemembersReceived.Should().BeFalse();
        (first, waiting, handled).Should().Be((true, false, true));
        (await outbox.ForgetReceivedAsync(now.AddDays(1), CancellationToken)).Should().Be(0);
    }

    [Fact]
    public async Task Events_are_written_and_read_with_the_SerializerOptions()
    {
        await using var events = EventApp.Create(options => options.SerializerOptions = JsonSerializerOptions.Web);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
        var stored = await events.App.OutboxAsync();

        await events.App.DeliverEventsAsync();

        stored.Should().OnlyContain(message => message.Payload == """{"id":"a"}""");
        events.Deliveries.Of(nameof(AddNote.RecordNoteAdded)).Should().Equal("a");
    }

    [Fact]
    public async Task A_handler_that_runs_longer_than_the_lock_is_cancelled_and_tried_again()
    {
        await using var events = EventApp.Create(options => options.LockDuration = TimeSpan.FromSeconds(1));
        events.Failures.Work = (_, _, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        await events.App.Dispatcher.SendAsync(new DoWork.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();
        var failed = (await events.App.OutboxAsync()).Should().ContainSingle().Subject;
        events.Failures.Work = (_, _, _) => Task.CompletedTask;
        events.Clock.Advance(TimeSpan.FromSeconds(2));
        await events.App.DeliverEventsAsync();

        failed.Error.Should().StartWith("System.TimeoutException: The delivery took longer than the LockDuration");
        failed.NextAttemptAt.Should().Be(events.Clock.UtcNow);
        events.Deliveries.Of(nameof(DoWork.Worker)).Should().Equal("a");
    }

    [Fact]
    public async Task After_a_slow_handler_the_other_rows_are_claimed_again_without_losing_an_attempt()
    {
        await using var events = EventApp.Create(options => options.LockDuration = TimeSpan.FromMinutes(5));
        var attempts = new List<int>();
        events.Failures.Work = (_, attempt, _) =>
        {
            // Of the five minutes, the next row of the batch would have four left.
            events.Clock.Advance(TimeSpan.FromMinutes(1));
            attempts.Add(attempt);
            return Task.CompletedTask;
        };
        await events.App.Dispatcher.SendAsync(new DoWork.Command("a"), CancellationToken);
        await events.App.Dispatcher.SendAsync(new DoWork.Command("b"), CancellationToken);

        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(DoWork.Worker)).Should().BeEquivalentTo("a", "b");
        attempts.Should().Equal(1, 1);
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task When_the_app_stops_what_was_claimed_and_not_delivered_is_given_back()
    {
        await using var events = EventApp.Create();
        using var stopping = new CancellationTokenSource();
        events.Failures.Work = async (_, _, cancellationToken) =>
        {
            await stopping.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        };
        await events.App.Dispatcher.SendAsync(new DoWork.Command("a"), CancellationToken);
        await events.App.Dispatcher.SendAsync(new DoWork.Command("b"), CancellationToken);

        var deliver = () => events.App.Services.GetRequiredService<Events.OutboxDelivery>().DeliverDueAsync(stopping.Token);

        await deliver.Should().ThrowAsync<OperationCanceledException>();
        (await events.App.OutboxAsync()).Should().HaveCount(2).And.OnlyContain(row => row.Attempts == 0 && row.NextAttemptAt == events.Clock.UtcNow && row.Error == null);
    }

    [Fact]
    public async Task An_event_whose_delivery_never_ends_is_given_up_too()
    {
        await using var events = EventApp.Create(options => options.MaxAttempts = 2);
        await events.App.Dispatcher.SendAsync(new DoWork.Command("a"), CancellationToken);

        // The app went down during both attempts: they were counted, and nothing else was recorded.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var scope = events.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IOutbox>().ClaimAsync(1, events.Clock.UtcNow, events.Clock.UtcNow, CancellationToken);
        }

        await events.App.DeliverEventsAsync();

        var row = (await events.App.OutboxAsync()).Should().ContainSingle().Subject;
        row.NextAttemptAt.Should().BeNull();
        row.Error.Should().Contain("Its delivery began 2 times and never came to an end");
        events.Deliveries.All.Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_that_another_instance_delivered_is_left()
    {
        var outbox = OutboxWith("a");
        outbox.RemoveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
        await using var events = EventApp.Create(more: (dispatcher, _) => dispatcher.Services.Replace(ServiceDescriptor.Scoped(_ => outbox)));

        await events.App.DeliverEventsAsync();

        events.Deliveries.All.Should().BeEmpty();
        await outbox.DidNotReceive().FailAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failure_that_cannot_be_recorded_does_not_hold_up_the_other_events()
    {
        var outbox = OutboxWith("a", "b");
        outbox.RemoveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        outbox.FailAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("The database is down."));
        await using var events = EventApp.Create(more: (dispatcher, _) => dispatcher.Services.Replace(ServiceDescriptor.Scoped(_ => outbox)));
        events.Failures.Work = (subject, _, _) => subject is "a" ? throw new InvalidOperationException("Failed.") : Task.CompletedTask;

        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(DoWork.Worker)).Should().Equal("b");
    }

    [Fact]
    public async Task An_event_that_was_received_under_an_old_name_of_the_handler_is_recognized()
    {
        await using var events = EventApp.Create();
        var receiver = events.App.Services.GetRequiredService<IEventReceiver>();
        var envelope = new EventEnvelope(Guid.NewGuid(), EventNames.Of(typeof(DoWork.WorkAsked)), """{"Id":"a"}""", UserId: null, UserName: null, Depth: 1);

        // As the version of the app from before the rename stored it.
        await receiver.ReceiveAsync(envelope, "old-work", CancellationToken);
        await events.App.DeliverEventsAsync();
        await receiver.ReceiveAsync(envelope, "work", CancellationToken);
        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(DoWork.Worker)).Should().Equal("a");
    }

    [Fact]
    public void A_handler_of_an_interface_would_never_get_an_event()
    {
        var register = () => new ServiceCollection().AddDispatcher([typeof(EveryEvent)]).WithEvents();

        register.Should().Throw<InvalidOperationException>().WithMessage("*EventDeliveryTests.EveryEvent handles IEvent, which is an interface or an abstract class*");
    }

    /// <summary>An outbox with a row for the Worker per subject, all of them due once.</summary>
    private static IOutbox OutboxWith(params string[] subjects)
    {
        IReadOnlyList<OutboxMessage> due = [.. subjects.Select(subject => new OutboxMessage(
            Guid.NewGuid(), Guid.NewGuid(), EventNames.Of(typeof(DoWork.WorkAsked)), $$"""{"Id":"{{subject}}"}""", "work", UserId: null, UserName: null, Depth: 1, DateTime.UtcNow, Attempts: 1, DateTime.UtcNow, Error: null))];
        var outbox = Substitute.For<IOutbox>();
        outbox.ClaimAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(due), Task.FromResult<IReadOnlyList<OutboxMessage>>([]));
        return outbox;
    }

    private sealed class EveryEvent : IEventHandler<IEvent>
    {
        public Task HandleAsync(IEvent @event, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static EventEnvelope Envelope(string id) =>
        new(Guid.NewGuid(), EventNames.Of(typeof(AddNote.NoteAdded)), $$"""{"Id":"{{id}}"}""", UserId: null, UserName: null, Depth: 1);

    /// <summary>A DbContext of an app that maps the outbox, and not the inbox.</summary>
    public sealed class OutboxOnlyDbContext(DbContextOptions<OutboxOnlyDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddDispatcherOutbox();
    }
}
