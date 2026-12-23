using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.CachingTestFeatures;

namespace Net.Dispatcher.Tests;

public sealed class CachingTests
{
    private readonly Runs runs = new();
    private readonly ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, "ann"), new Claim(ClaimTypes.Role, Users.AdminRole)], "Test");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_same_request_gets_the_cached_response()
    {
        await using var app = CreateApp();

        var first = await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        var second = await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        var other = await app.Dispatcher.SendAsync(new GetPersonal.Request("b"), CancellationToken);

        first.Should().Be(new Response(1, "ann"));
        second.Should().Be(first);
        other.Should().Be(new Response(2, "ann"));
    }

    [Fact]
    public async Task Every_user_has_responses_of_their_own()
    {
        await using var app = CreateApp();
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        SignIn("bob");
        var ofBob = await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        SignIn("ann");
        var ofAnn = await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        ofBob.Should().Be(new Response(2, "bob"));
        ofAnn.Should().Be(new Response(1, "ann"));
    }

    [Fact]
    public async Task Users_share_a_response_that_is_the_same_for_all()
    {
        await using var app = CreateApp();
        await app.Dispatcher.SendAsync(new GetShared.Request(), CancellationToken);

        SignIn("bob");
        await app.Dispatcher.SendAsync(new GetShared.Request(), CancellationToken);

        runs.Count.Should().Be(1);
    }

    [Fact]
    public async Task Nothing_is_cached_for_a_user_without_an_id()
    {
        await using var app = CreateApp();
        SignIn(id: null);

        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        runs.Count.Should().Be(2);
    }

    [Fact]
    public async Task Every_culture_has_responses_of_its_own()
    {
        await using var app = CreateApp();
        await app.Dispatcher.SendAsync(new GetShared.Request(), CancellationToken);

        // Only in this test: the culture goes with the async flow.
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("nl-BE");
        await app.Dispatcher.SendAsync(new GetShared.Request(), CancellationToken);

        runs.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_user_who_may_no_longer_send_the_request_does_not_get_the_cached_response()
    {
        await using var app = CreateApp();
        await app.Dispatcher.SendAsync(new GetForAdmins.Request(), CancellationToken);
        identity.RemoveClaim(identity.FindFirst(ClaimTypes.Role));

        var send = () => app.Dispatcher.SendAsync(new GetForAdmins.Request(), CancellationToken);

        await send.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_response_expires()
    {
        await using var app = CreateApp();
        var request = new GetPersonal.Request("a", Milliseconds: 200);
        await app.Dispatcher.SendAsync(request, CancellationToken);

        await Eventually.HoldsAsync(async () => (await app.Dispatcher.SendAsync(request, CancellationToken)).Run > 1, "the Response expired");
    }

    [Fact]
    public async Task A_request_can_choose_not_to_be_cached()
    {
        await using var app = CreateApp();

        await app.Dispatcher.SendAsync(new GetPersonal.Request("a", Milliseconds: 0), CancellationToken);
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a", Milliseconds: 0), CancellationToken);

        runs.Count.Should().Be(2);
    }

    [Fact]
    public async Task Requests_at_the_same_time_run_one_handler()
    {
        await using var app = CreateApp();
        var release = new TaskCompletionSource();
        runs.Wait = (_, _) => release.Task;

        var sending = Enumerable.Range(0, 10).Select(_ => app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken)).ToList();
        release.SetResult();
        var responses = await Task.WhenAll(sending);

        responses.Should().OnlyContain(response => response.Run == 1);
        runs.Count.Should().Be(1);
    }

    [Fact]
    public async Task One_that_is_cancelled_does_not_take_the_others_with_it()
    {
        await using var app = CreateApp();
        using var cancelled = new CancellationTokenSource();
        runs.Wait = (run, cancellationToken) => run is 1 ? Task.Delay(Timeout.Infinite, cancellationToken) : Task.CompletedTask;
        var first = app.Dispatcher.SendAsync(new GetPersonal.Request("a"), cancelled.Token);
        await Eventually.HoldsAsync(() => runs.Count is 1, "the first Handler runs");
        var second = app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        await cancelled.CancelAsync();

        var waitForFirst = () => first;
        await waitForFirst.Should().ThrowAsync<OperationCanceledException>();
        (await second).Run.Should().Be(2);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("filter:a")]
    public async Task A_command_forgets_what_it_changed_for_every_user(string tag)
    {
        await using var app = CreateApp();
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        SignIn("bob");

        await app.Dispatcher.SendAsync(new Change.Command(tag), CancellationToken);

        SignIn("ann");
        (await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken)).Run.Should().Be(2);
    }

    [Fact]
    public async Task A_response_that_was_read_before_the_change_does_not_stay_after_it()
    {
        await using var app = CreateApp();
        var release = new TaskCompletionSource();
        runs.Wait = (run, _) => run is 1 ? release.Task : Task.CompletedTask;
        var before = app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        await Eventually.HoldsAsync(() => runs.Count is 1, "the first Handler runs");

        await app.Dispatcher.SendAsync(new Change.Command("all"), CancellationToken);
        var during = app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        release.SetResult();

        (await before).Run.Should().Be(1);
        (await during).Run.Should().Be(2);

        // The first one removes its old Response, which may come just after the second one stored the new one.
        (await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken)).Run.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task An_old_response_is_not_stored_when_nobody_else_waits_for_it()
    {
        await using var app = CreateApp();
        var release = new TaskCompletionSource();
        runs.Wait = (run, _) => run is 1 ? release.Task : Task.CompletedTask;
        var before = app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        await Eventually.HoldsAsync(() => runs.Count is 1, "the first Handler runs");

        await app.Dispatcher.SendAsync(new Change.Command("all"), CancellationToken);
        release.SetResult();
        await before;

        (await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken)).Run.Should().Be(2);
    }

    [Fact]
    public async Task An_event_handler_forgets_too()
    {
        await using var app = TestApp.Create(FeatureTypes.NestedIn(typeof(CachingTestFeatures)).Concat(FeatureTypes.NestedIn(typeof(CachingEventTestFeatures))), (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>().WithEvents();
            dispatcher.Services.AddSingleton(runs).AddHybridCache();
        });
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        await app.Dispatcher.SendAsync(new CachingEventTestFeatures.Announce.Command("all"), CancellationToken);
        await app.DeliverEventsAsync();

        (await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken)).Run.Should().Be(2);
    }

    [Fact]
    public async Task A_command_leaves_the_other_responses_alone()
    {
        await using var app = CreateApp();
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        await app.Dispatcher.SendAsync(new Change.Command("filter:b"), CancellationToken);
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        runs.Count.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forgetting_waits_until_the_transaction_is_over(bool fail)
    {
        var cache = new RecordingCache();
        await using var app = CreateApp(cache);

        var send = () => app.Dispatcher.SendAsync(new Change.Command("all", fail), CancellationToken);

        if (fail)
        {
            await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("The change failed.");
        }
        else
        {
            await send();
        }

        cache.Log.Should().Equal("transaction over", "forget all");
    }

    [Fact]
    public async Task A_cache_that_is_down_does_not_fail_a_command_that_committed()
    {
        await using var app = CreateApp(new RecordingCache { IsDown = true });

        var send = () => app.Dispatcher.SendAsync(new Change.Command("all"), CancellationToken);

        await send.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Forgetting_outside_a_command_is_a_mistake()
    {
        await using var app = CreateApp();
        await using var scope = app.Services.CreateAsyncScope();

        var forget = () => scope.ServiceProvider.GetRequiredService<ICachedResponses>().Forget("all");

        forget.Should().Throw<InvalidOperationException>().WithMessage("Forget was called outside a Command*");
    }

    [Fact]
    public async Task The_app_does_not_start_without_a_cache()
    {
        await using var app = TestApp.Create(FeatureTypes.NestedIn(typeof(CachingTestFeatures)), (dispatcher, _) => dispatcher.Services.AddSingleton(runs));

        var start = app.StartHostedServicesAsync;
        var forget = () => app.Dispatcher.SendAsync(new Change.Command("all"), CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*call services.AddHybridCache()*");
        await forget.Should().ThrowAsync<InvalidOperationException>().WithMessage("*call services.AddHybridCache()*");
    }

    [Fact]
    public void A_command_is_never_cached()
    {
        var create = () => new ServiceCollection().AddDispatcher(FeatureTypes.NestedIn(typeof(CachedCommandTestFeatures)));

        create.Should().Throw<InvalidOperationException>().WithMessage("*Command implements ICachedRequest, but is a Command*");
    }

    [Fact]
    public async Task The_span_says_whether_the_response_came_from_the_cache()
    {
        using var spans = new SpanRecorder();
        await using var app = CreateApp();

        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);
        await app.Dispatcher.SendAsync(new GetPersonal.Request("a"), CancellationToken);

        spans.Spans.Where(span => span.DisplayName is "GetPersonal.Request").OrderBy(span => span.StartTimeUtc)
            .Select(span => span.GetTagItem("dispatcher.request.cached")).Should().Equal(false, true);
    }

    private TestApp CreateApp(RecordingCache? cache = null) =>
        TestApp.Create(FeatureTypes.NestedIn(typeof(CachingTestFeatures)), (dispatcher, _) =>
        {
            dispatcher.Services.AddSingleton(runs);
            if (cache is null)
            {
                dispatcher.Services.AddHybridCache();
                return;
            }

            dispatcher.Services.AddSingleton<HybridCache>(cache);
            dispatcher.Services.AddSingleton(cache.Log);
            dispatcher.WithTransactions<LoggingTransactions>();
        }, new ClaimsPrincipal(identity));

    private void SignIn(string? id)
    {
        identity.RemoveClaim(identity.FindFirst(ClaimTypes.NameIdentifier));
        if (id is not null)
        {
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, id));
        }
    }

    private sealed class LoggingTransactions(List<string> log) : ITransactionProvider
    {
        public async Task<TResponse> RunCommandAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken)
        {
            try
            {
                return await command();
            }
            finally
            {
                log.Add("transaction over");
            }
        }

        public Task<TResponse> RunReadAsync<TResponse>(Func<Task<TResponse>> read, CancellationToken cancellationToken) => read();
    }

    /// <summary>A cache that keeps nothing, and tells what it was asked to forget.</summary>
    private sealed class RecordingCache : HybridCache
    {
        public List<string> Log { get; } = [];

        public bool IsDown { get; init; }

        public override ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state, Func<TState, CancellationToken, ValueTask<T>> factory, HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) =>
            factory(state, cancellationToken);

        public override ValueTask SetAsync<T>(string key, T value, HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            if (IsDown) throw new InvalidOperationException("The cache is down.");

            Log.Add($"forget {tag}");
            return ValueTask.CompletedTask;
        }
    }
}
