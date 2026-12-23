using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.EventTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>IGivenUpEvents: the events that failed MaxAttempts times are listed, delivered again or removed.</summary>
public sealed class GivenUpEventsTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_that_was_given_up_is_listed_with_its_error_and_delivered_again_on_request()
    {
        await using var events = await CreateWithGivenUpAsync("a");
        var givenUp = events.App.Services.GetRequiredService<IGivenUpEvents>();

        var listed = (await givenUp.ListAsync(cancellationToken: CancellationToken)).Should().ContainSingle().Subject;
        listed.Handler.Should().Be(EventNames.Of(typeof(AddNote.ArchiveNote)));
        listed.Error.Should().Be("System.InvalidOperationException: Archiving a failed.");
        listed.CreatedAt.Kind.Should().Be(DateTimeKind.Utc);

        events.Failures.Fail("a", times: 0);
        (await givenUp.RetryAsync(listed.Id, CancellationToken)).Should().BeTrue();
        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(AddNote.ArchiveNote)).Should().Equal("a");
        events.Deliveries.Of(nameof(AddNote.RecordNoteAdded)).Should().Equal("a");
        (await events.App.OutboxAsync()).Should().BeEmpty();
        (await givenUp.RetryAsync(listed.Id, CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task A_retried_event_gets_MaxAttempts_new_attempts()
    {
        await using var events = await CreateWithGivenUpAsync("a");
        var givenUp = events.App.Services.GetRequiredService<IGivenUpEvents>();

        // Both attempts are needed: the first one fails again.
        events.Failures.Fail("a", times: 1);
        (await givenUp.RetryAllAsync(CancellationToken)).Should().Be(1);
        await events.App.DeliverEventsAsync();

        events.Deliveries.Of(nameof(AddNote.ArchiveNote)).Should().Equal("a");
        (await events.App.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Retrying_all_leaves_an_event_alone_that_still_waits()
    {
        await using var events = await CreateWithGivenUpAsync("a", "b");
        await events.App.Dispatcher.SendAsync(new AddNote.Command("c"), CancellationToken);
        var givenUp = events.App.Services.GetRequiredService<IGivenUpEvents>();
        var waiting = (await events.App.OutboxAsync()).Where(message => message.NextAttemptAt is not null).Select(message => message.Id).ToList();

        var removed = await givenUp.RemoveAsync(waiting[0], CancellationToken);
        var retried = await givenUp.RetryAsync(waiting[0], CancellationToken);
        var all = await givenUp.RetryAllAsync(CancellationToken);

        waiting.Should().HaveCount(2);
        removed.Should().BeFalse();
        retried.Should().BeFalse();
        all.Should().Be(2);
        (await events.App.OutboxAsync()).Should().HaveCount(4).And.OnlyContain(message => message.NextAttemptAt != null);
    }

    [Fact]
    public async Task A_removed_event_is_gone()
    {
        await using var events = await CreateWithGivenUpAsync("a", "b");
        var givenUp = events.App.Services.GetRequiredService<IGivenUpEvents>();
        var first = (await givenUp.ListAsync(count: 1, CancellationToken)).Should().ContainSingle().Subject;

        var removed = await givenUp.RemoveAsync(first.Id, CancellationToken);
        var removedAgain = await givenUp.RemoveAsync(first.Id, CancellationToken);

        removed.Should().BeTrue();
        removedAgain.Should().BeFalse();
        (await givenUp.ListAsync(cancellationToken: CancellationToken)).Should().ContainSingle().Which.Id.Should().NotBe(first.Id);
    }

    [Fact]
    public async Task A_retried_event_wakes_the_background_service()
    {
        await using var events = await CreateWithGivenUpAsync("a");
        await events.App.StartHostedServicesAsync();
        events.Failures.Fail("a", times: 0);

        await events.App.Services.GetRequiredService<IGivenUpEvents>().RetryAllAsync(CancellationToken);

        await Eventually.HoldsAsync(() => events.Deliveries.Of(nameof(AddNote.ArchiveNote)) is ["a"], "the retried event was delivered");
    }

    [Fact]
    public async Task An_outbox_of_your_own_without_these_members_says_so()
    {
        await using var events = EventApp.Create(more: (dispatcher, _) => dispatcher.WithOutbox<MinimalOutbox>());

        var list = () => events.App.Services.GetRequiredService<IGivenUpEvents>().ListAsync(cancellationToken: CancellationToken);

        await list.Should().ThrowAsync<NotSupportedException>().WithMessage("MinimalOutbox does not implement IOutbox.GetGivenUpAsync.");
    }

    /// <summary>An app that gave up on ArchiveNote for each of <paramref name="ids"/>, after two attempts.</summary>
    private static async Task<EventApp> CreateWithGivenUpAsync(params string[] ids)
    {
        var events = EventApp.Create(options =>
        {
            options.MaxAttempts = 2;
            options.RetryDelay = _ => TimeSpan.Zero;
            options.PollingInterval = TimeSpan.FromHours(1);
        });
        foreach (var id in ids)
        {
            events.Failures.Fail(id, times: 2);
            await events.App.Dispatcher.SendAsync(new AddNote.Command(id), CancellationToken);
            await events.App.DeliverEventsAsync();
            events.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        return events;
    }
}
