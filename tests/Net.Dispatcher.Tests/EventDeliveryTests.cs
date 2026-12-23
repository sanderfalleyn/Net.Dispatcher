using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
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

    private static EventEnvelope Envelope(string id) =>
        new(Guid.NewGuid(), EventNames.Of(typeof(AddNote.NoteAdded)), $$"""{"Id":"{{id}}"}""", UserId: null, UserName: null, Depth: 1);

    /// <summary>A DbContext of an app that maps the outbox, and not the inbox.</summary>
    public sealed class OutboxOnlyDbContext(DbContextOptions<OutboxOnlyDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddDispatcherOutbox();
    }
}
