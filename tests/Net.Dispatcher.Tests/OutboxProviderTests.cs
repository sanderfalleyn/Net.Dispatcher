using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>The outbox of each transaction provider: EF Core, Dapper and NHibernate behave the same.</summary>
public sealed class OutboxProviderTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public static TheoryData<string> Providers => TestInfrastructure.Providers.All;

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task An_event_handler_changes_data_through_the_provider_in_its_own_transaction(string provider)
    {
        await using var app = CreateApp(provider, out _);
        await app.Dispatcher.SendAsync(CommandOf(provider, "a"), CancellationToken);
        var stored = await app.OutboxAsync();

        await app.DeliverEventsAsync();

        stored.Should().ContainSingle().Which.Payload.Should().Be("""{"Id":"a"}""");
        (await NotesAsync(app)).Should().Equal("a", "a-handled");
        (await app.OutboxAsync()).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_failed_command_stores_no_events(string provider)
    {
        await using var app = CreateApp(provider, out _);

        var send = () => app.Dispatcher.SendAsync(CommandOf(provider, "a", fail: true), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>();
        (await app.OutboxAsync()).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_claim_counts_the_attempt_and_locks_the_row_until_the_lock_expires(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        await app.Dispatcher.SendAsync(CommandOf(provider, "a"), CancellationToken);
        await app.Dispatcher.SendAsync(CommandOf(provider, "b"), CancellationToken);
        var now = clock.UtcNow;
        var lockedUntil = now.AddMinutes(5);

        var first = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(1, now, lockedUntil, CancellationToken));
        var second = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now, lockedUntil, CancellationToken));
        var locked = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now, lockedUntil, CancellationToken));
        var afterTheLock = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, lockedUntil, lockedUntil.AddMinutes(5), CancellationToken));

        var claimed = first.Should().ContainSingle().Subject;
        claimed.EventType.Should().Be(EventNames.Of(typeof(ProviderEventTestFeatures.NoteAdded)));
        claimed.Handler.Should().EndWith("AddHandledNote");
        claimed.Attempts.Should().Be(1);
        claimed.NextAttemptAt.Should().Be(lockedUntil);
        second.Should().ContainSingle().Which.Id.Should().NotBe(claimed.Id);
        locked.Should().BeEmpty();
        afterTheLock.Should().HaveCount(2).And.OnlyContain(message => message.Attempts == 2);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_row_that_is_given_back_is_due_again_with_its_attempt_taken_back(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        await app.Dispatcher.SendAsync(CommandOf(provider, "a"), CancellationToken);
        var now = clock.UtcNow;
        var first = (await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now, now.AddMinutes(5), CancellationToken))).Single();
        await WithOutboxAsync(app, outbox => ReleaseAsync(outbox, first));
        var second = (await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now, now.AddMinutes(5), CancellationToken))).Single();
        var third = (await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now.AddMinutes(5), now.AddMinutes(10), CancellationToken))).Single();

        // The claim of the second one has passed, and another instance has the row now.
        await WithOutboxAsync(app, outbox => ReleaseAsync(outbox, second));

        (first.Attempts, second.Attempts, third.Attempts).Should().Be((1, 1, 2));
        (await app.OutboxAsync()).Should().ContainSingle().Which.Should().Match<OutboxMessage>(row => row.Attempts == 2 && row.NextAttemptAt == now.AddMinutes(10));

        async Task<bool> ReleaseAsync(IOutbox outbox, OutboxMessage message)
        {
            await outbox.ReleaseAsync(message, now, CancellationToken);
            return true;
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_failure_records_the_error_and_when_to_try_again(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        await app.Dispatcher.SendAsync(CommandOf(provider, "a"), CancellationToken);
        var now = clock.UtcNow;
        var claimed = (await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now, now.AddMinutes(5), CancellationToken))).Single();

        await WithOutboxAsync(app, outbox => outbox.FailAsync(claimed.Id, "It failed.", now.AddMinutes(1), CancellationToken));
        var tooSoon = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now, now.AddMinutes(5), CancellationToken));
        var again = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now.AddMinutes(1), now.AddMinutes(6), CancellationToken));
        await WithOutboxAsync(app, outbox => outbox.FailAsync(claimed.Id, "Given up.", nextAttemptAt: null, CancellationToken));
        var givenUp = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, now.AddDays(1), now.AddDays(2), CancellationToken));

        tooSoon.Should().BeEmpty();
        var retried = again.Should().ContainSingle().Subject;
        retried.Error.Should().Be("It failed.");
        retried.Attempts.Should().Be(2);
        givenUp.Should().BeEmpty();
        var row = (await app.OutboxAsync()).Should().ContainSingle().Subject;
        row.Error.Should().Be("Given up.");
        row.NextAttemptAt.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Contains_finds_an_event_for_its_handler_and_remove_tells_whether_it_removed_it(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        await app.Dispatcher.SendAsync(CommandOf(provider, "a"), CancellationToken);
        var row = (await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, clock.UtcNow, clock.UtcNow.AddMinutes(5), CancellationToken))).Single();

        var containsIt = await WithOutboxAsync(app, outbox => outbox.ContainsAsync(row.EventId, row.Handler!, CancellationToken));
        var containsOther = await WithOutboxAsync(app, outbox => outbox.ContainsAsync(row.EventId, "Another.Handler", CancellationToken));
        var removed = await WithOutboxAsync(app, outbox => outbox.RemoveAsync(row.Id, CancellationToken));
        var removedAgain = await WithOutboxAsync(app, outbox => outbox.RemoveAsync(row.Id, CancellationToken));

        containsIt.Should().BeTrue();
        containsOther.Should().BeFalse();
        removed.Should().BeTrue();
        removedAgain.Should().BeFalse();
        (await app.OutboxAsync()).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_row_keeps_the_trace_in_which_its_event_was_raised(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        using var trace = new Activity("a trace of the test").SetIdFormat(ActivityIdFormat.W3C).Start();
        await app.Dispatcher.SendAsync(CommandOf(provider, "a"), CancellationToken);

        var claimed = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, clock.UtcNow, clock.UtcNow.AddMinutes(5), CancellationToken));

        claimed.Should().ContainSingle().Which.TraceParent.Should().Be(trace.Id);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_status_counts_what_waits_and_what_was_given_up(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        var empty = await WithOutboxAsync(app, outbox => outbox.GetStatusAsync(CancellationToken));
        var now = clock.UtcNow;
        await GiveUpAsync(app, provider, "a", clock);
        await app.Dispatcher.SendAsync(CommandOf(provider, "b"), CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        await app.Dispatcher.SendAsync(CommandOf(provider, "c"), CancellationToken);

        var status = await WithOutboxAsync(app, outbox => outbox.GetStatusAsync(CancellationToken));

        empty.Should().Be(new OutboxStatus(Waiting: 0, NextAttemptAt: null, GivenUp: 0));
        status.Should().Be(new OutboxStatus(Waiting: 2, NextAttemptAt: now, GivenUp: 1));
        status.NextAttemptAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Rows_given_up_are_listed_oldest_first_and_tried_again_or_removed_one_by_one_or_all(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            await GiveUpAsync(app, provider, id, clock);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        await app.Dispatcher.SendAsync(CommandOf(provider, "waiting"), CancellationToken);
        var waiting = (await app.OutboxAsync()).Single(row => row.NextAttemptAt is not null);
        var now = clock.UtcNow;

        var firstTwo = await WithOutboxAsync(app, outbox => outbox.GetGivenUpAsync(2, CancellationToken));
        var retriedOne = await WithOutboxAsync(app, outbox => outbox.RetryGivenUpAsync(firstTwo[0].Id, now, CancellationToken));
        var retriedWaiting = await WithOutboxAsync(app, outbox => outbox.RetryGivenUpAsync(waiting.Id, now, CancellationToken));
        var removedOne = await WithOutboxAsync(app, outbox => outbox.RemoveGivenUpAsync(firstTwo[1].Id, CancellationToken));
        var removedWaiting = await WithOutboxAsync(app, outbox => outbox.RemoveGivenUpAsync(waiting.Id, CancellationToken));
        var retriedAll = await WithOutboxAsync(app, outbox => outbox.RetryGivenUpAsync(id: null, now, CancellationToken));

        firstTwo.Select(row => row.Payload).Should().Equal("""{"Id":"a"}""", """{"Id":"b"}""");
        firstTwo[0].Error.Should().Be("Given up.");
        retriedOne.Should().Be(1);
        retriedWaiting.Should().Be(0);
        removedOne.Should().BeTrue();
        removedWaiting.Should().BeFalse();
        retriedAll.Should().Be(2);
        var rows = await app.OutboxAsync();
        rows.Select(row => row.Payload).Should().Equal("""{"Id":"a"}""", """{"Id":"c"}""", """{"Id":"d"}""", """{"Id":"waiting"}""");
        rows.Should().OnlyContain(row => row.Attempts == 0 && row.NextAttemptAt == now);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_inbox_recognizes_an_event_after_its_handler_ran_until_it_is_forgotten(string provider)
    {
        await using var app = CreateApp(provider, out var clock);
        var receiver = app.Services.GetRequiredService<IEventReceiver>();
        var handler = receiver.Subscriptions.Should().ContainSingle().Subject.Handler;
        var envelope = new EventEnvelope(Guid.NewGuid(), EventNames.Of(typeof(ProviderEventTestFeatures.NoteAdded)), """{"Id":"a"}""", UserId: null, UserName: null, Depth: 1);

        await receiver.ReceiveAsync(envelope, handler, CancellationToken);
        await app.DeliverEventsAsync();
        await receiver.ReceiveAsync(envelope, handler, CancellationToken);
        var afterTheDuplicate = await app.OutboxAsync();
        var forgottenTooSoon = await WithOutboxAsync(app, outbox => outbox.ForgetReceivedAsync(clock.UtcNow, CancellationToken));
        var forgotten = await WithOutboxAsync(app, outbox => outbox.ForgetReceivedAsync(clock.UtcNow.AddSeconds(1), CancellationToken));
        await receiver.ReceiveAsync(envelope, handler, CancellationToken);

        (await NotesAsync(app)).Should().Equal("a-handled");
        afterTheDuplicate.Should().BeEmpty();
        forgottenTooSoon.Should().Be(0);
        forgotten.Should().Be(1);
        (await app.OutboxAsync()).Should().ContainSingle().Which.EventId.Should().Be(envelope.EventId);
    }

    /// <summary>Sends a Command, and gives up on the one delivery of its event.</summary>
    private static async Task GiveUpAsync(TestApp app, string provider, string id, TestClock clock)
    {
        await app.Dispatcher.SendAsync(CommandOf(provider, id), CancellationToken);
        var claimed = await WithOutboxAsync(app, outbox => outbox.ClaimAsync(10, clock.UtcNow, clock.UtcNow.AddMinutes(5), CancellationToken));
        await WithOutboxAsync(app, outbox => outbox.FailAsync(claimed.Single().Id, "Given up.", nextAttemptAt: null, CancellationToken));
    }

    private static TestApp CreateApp(string provider, out TestClock clock)
    {
        var appClock = new TestClock();
        clock = appClock;
        return TestApp.Create(ProviderEventTestFeatures.TypesOf(provider), (dispatcher, connectionString) =>
        {
            TestInfrastructure.Providers.Choose(dispatcher, provider, connectionString);
            dispatcher.WithEvents();
            dispatcher.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(appClock));
        });
    }

    private static ICommand CommandOf(string provider, string id, bool fail = false) => provider switch
    {
        "EntityFrameworkCore" => new ProviderEventTestFeatures.OnEntityFrameworkCore.Command(id, fail),
        "Dapper" => new ProviderEventTestFeatures.OnDapper.Command(id, fail),
        _ => new ProviderEventTestFeatures.OnNHibernate.Command(id, fail),
    };

    private static async Task<T> WithOutboxAsync<T>(TestApp app, Func<IOutbox, Task<T>> use)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<IOutbox>());
    }

    private static async Task WithOutboxAsync(TestApp app, Func<IOutbox, Task> use)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await use(scope.ServiceProvider.GetRequiredService<IOutbox>());
    }

    private static Task<List<string>> NotesAsync(TestApp app) =>
        app.QueryAsync(db => db.Notes.Select(note => note.Id).OrderBy(id => id).ToListAsync(CancellationToken));
}
