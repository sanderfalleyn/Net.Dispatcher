using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Net.Dispatcher.Tests.TestInfrastructure;
using NHibernate;

namespace Net.Dispatcher.Tests;

/// <summary>The outbox of each transaction provider: EF Core, Dapper and NHibernate behave the same.</summary>
public sealed class OutboxProviderTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public static TheoryData<string> Providers => new() { "EntityFrameworkCore", "Dapper", "NHibernate" };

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

    private static TestApp CreateApp(string provider, out TestClock clock)
    {
        var appClock = new TestClock();
        clock = appClock;
        return TestApp.Create(ProviderEventTestFeatures.TypesOf(provider), (dispatcher, connectionString) =>
        {
            switch (provider)
            {
                case "EntityFrameworkCore":
                    dispatcher.WithEntityFrameworkCore<TestDbContext>();
                    break;
                case "Dapper":
                    dispatcher.WithDapper(_ => new SqliteConnection(connectionString));
                    break;
                default:
                    dispatcher.Services.AddSingleton(NHibernateSetup.CreateSessionFactory(connectionString));
                    dispatcher.Services.AddScoped(services => services.GetRequiredService<ISessionFactory>().OpenSession());
                    dispatcher.WithNHibernate();
                    break;
            }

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
