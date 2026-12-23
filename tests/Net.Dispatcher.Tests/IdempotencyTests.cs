using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.IdempotencyTestFeatures;

namespace Net.Dispatcher.Tests;

public sealed class IdempotencyTests
{
    private readonly Runs runs = new();
    private readonly TestClock clock = new();
    private readonly HandledCommands stored = new();

    public static TheoryData<string> AllProviders => Providers.All;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(AllProviders))]
    public async Task A_command_that_arrives_twice_runs_once_and_gives_the_first_response_again(string provider)
    {
        await using var app = CreateApp(provider);

        var first = await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);
        var second = await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);

        first.Should().Be(new Receipt(1, "a"));
        second.Should().Be(first);
        (await NotesAsync(app)).Should().Equal("a-1");
    }

    [Theory]
    [MemberData(nameof(AllProviders))]
    public async Task A_failed_command_is_not_remembered(string provider)
    {
        await using var app = CreateApp(provider);
        var fail = () => app.Dispatcher.SendAsync(new Pay.Command("a", "key", Fail: true), CancellationToken);
        await fail.Should().ThrowAsync<InvalidOperationException>().WithMessage("The first payment failed.");

        var response = await fail();

        response.Number.Should().Be(2);
        (await NotesAsync(app)).Should().Equal("a-2");
    }

    [Theory]
    [MemberData(nameof(AllProviders))]
    public async Task The_same_key_runs_again_after_the_command_is_forgotten(string provider)
    {
        await using var app = CreateApp(provider, options => options.RememberFor = TimeSpan.FromHours(1));
        await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);

        clock.Advance(TimeSpan.FromMinutes(59));
        var remembered = await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(2));
        var forgotten = await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);

        remembered.Number.Should().Be(1);
        forgotten.Number.Should().Be(2);
        (await NotesAsync(app)).Should().Equal("a-1", "a-2");
    }

    [Theory]
    [MemberData(nameof(AllProviders))]
    public async Task Forgetting_removes_only_the_commands_from_before(string provider)
    {
        await using var app = CreateApp(provider);
        await app.Dispatcher.SendAsync(new Pay.Command("a", "old"), CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        await app.Dispatcher.SendAsync(new Pay.Command("a", "new"), CancellationToken);

        await using var scope = app.Services.CreateAsyncScope();
        var forgotten = await scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().ForgetAsync(clock.UtcNow, CancellationToken);
        var remembered = await app.Dispatcher.SendAsync(new Pay.Command("a", "new"), CancellationToken);

        forgotten.Should().Be(1);
        remembered.Number.Should().Be(2);
    }

    [Fact]
    public async Task A_command_without_a_key_runs_every_time()
    {
        await using var app = CreateApp("EntityFrameworkCore");

        await app.Dispatcher.SendAsync(new Pay.Command("a", Key: null), CancellationToken);
        await app.Dispatcher.SendAsync(new Pay.Command("a", Key: null), CancellationToken);

        runs.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_command_without_a_response_runs_once_too()
    {
        await using var app = CreateMemoryApp();

        await app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);
        await app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);

        runs.Count.Should().Be(1);
        stored.ById.Values.Should().ContainSingle().Which.Response.Should().BeNull();
    }

    [Fact]
    public async Task The_same_key_with_other_contents_is_a_conflict()
    {
        await using var app = CreateApp("EntityFrameworkCore");
        await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);

        var send = () => app.Dispatcher.SendAsync(new Pay.Command("b", "key"), CancellationToken);

        await send.Should().ThrowAsync<ConflictException>().WithMessage("This idempotency key was used before*");
        runs.Count.Should().Be(1);
    }

    [Fact]
    public async Task Another_command_or_another_user_may_use_the_same_key()
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "Test");
        await using var app = CreateMemoryApp(new ClaimsPrincipal(identity));

        await app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);
        await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);
        identity.RemoveClaim(identity.FindFirst(ClaimTypes.NameIdentifier));
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, "user-2"));
        await app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);

        runs.Count.Should().Be(3);
    }

    [Fact]
    public async Task A_user_who_may_no_longer_send_the_command_does_not_get_the_stored_response()
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Role, Users.AdminRole)], "Test");
        await using var app = CreateMemoryApp(new ClaimsPrincipal(identity));
        await app.Dispatcher.SendAsync(new Refund.Command("key"), CancellationToken);
        identity.RemoveClaim(identity.FindFirst(ClaimTypes.Role));

        var send = () => app.Dispatcher.SendAsync(new Refund.Command("key"), CancellationToken);

        await send.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task Of_two_that_run_at_the_same_time_the_second_gets_the_response_of_the_first()
    {
        await using var app = CreateMemoryApp();
        stored.Winner = command => command with { Response = """{"Number":42,"Note":"a"}""" };

        var response = await app.Dispatcher.SendAsync(new Pay.Command("a", "key"), CancellationToken);

        response.Number.Should().Be(42);
    }

    [Fact]
    public async Task A_key_without_WithIdempotency_is_a_mistake()
    {
        await using var app = CreateMemoryApp(withIdempotency: false);

        var send = () => app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("Confirm.Command has an idempotency key*WithIdempotency()*");
    }

    [Fact]
    public async Task A_user_without_an_id_cannot_have_a_key_of_their_own()
    {
        await using var app = CreateMemoryApp(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-1")], "Test")));

        var withKey = () => app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);
        var withoutKey = () => app.Dispatcher.SendAsync(new Pay.Command("a", Key: null), CancellationToken);

        await withKey.Should().ThrowAsync<InvalidOperationException>().WithMessage("Confirm.Command has an idempotency key*has no claim*nameidentifier*");
        await withoutKey.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_store_is_searched_as_the_user_who_sent_the_command()
    {
        var users = new List<string?>();
        await using var app = TestApp.Create(FeatureTypes.NestedIn(typeof(IdempotencyTestFeatures)), (dispatcher, _) =>
        {
            dispatcher.WithIdempotency().WithIdempotencyStore<StorePerUser>();
            dispatcher.Services.AddSingleton(users);
            dispatcher.Services.AddScoped<INoteWriter, NoNotes>();
            AddServices(dispatcher.Services);
        }, Users.Admin);

        await app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);

        users.Should().Equal("find for admin-1", "add for admin-1");
    }

    [Fact]
    public async Task The_app_does_not_start_without_a_store()
    {
        await using var app = TestApp.Create([], (dispatcher, _) => dispatcher.WithIdempotency());

        var start = app.StartHostedServicesAsync;

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("WithIdempotency needs a store*");
    }

    [Fact]
    public async Task The_app_forgets_old_commands_when_it_starts()
    {
        await using var app = CreateMemoryApp();
        await app.Dispatcher.SendAsync(new Confirm.Command("key"), CancellationToken);
        clock.Advance(TimeSpan.FromDays(2));

        await app.StartHostedServicesAsync();

        await Eventually.HoldsAsync(() => stored.ById.Count is 0, "the old Command was forgotten");
    }

    [Fact]
    public void A_request_that_only_reads_has_no_idempotency_key()
    {
        var create = () => new ServiceCollection().AddDispatcher(FeatureTypes.NestedIn(typeof(IdempotentReadTestFeatures)));

        create.Should().Throw<InvalidOperationException>().WithMessage("*Request implements IIdempotentCommand, but is not a Command*");
    }

    [Fact]
    public void WithIdempotency_refuses_a_time_that_is_not_positive_and_a_second_call()
    {
        var builder = new ServiceCollection().AddDispatcher([]);

        var zero = () => builder.WithIdempotency(options => options.RememberFor = TimeSpan.Zero);
        var twice = () => builder.WithIdempotency().WithIdempotency();

        zero.Should().Throw<ArgumentException>().WithMessage("RememberFor must be positive.*");
        twice.Should().Throw<InvalidOperationException>().WithMessage("WithIdempotency was called already.");
    }

    /// <summary>A store that looks at the user, as one database per tenant would.</summary>
    private sealed class StorePerUser(ICurrentUser user, List<string?> users) : IIdempotencyStore
    {
        public Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken)
        {
            users.Add($"find for {user.Id}");
            return Task.FromResult<HandledCommand?>(null);
        }

        public Task AddAsync(HandledCommand command, CancellationToken cancellationToken)
        {
            users.Add($"add for {user.Id}");
            return Task.CompletedTask;
        }

        public Task<int> ForgetAsync(DateTime before, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private TestApp CreateApp(string provider, Action<IdempotencyOptions>? configure = null) =>
        TestApp.Create(FeatureTypes.NestedIn(typeof(IdempotencyTestFeatures)), (dispatcher, connectionString) =>
        {
            Providers.Choose(dispatcher, provider, connectionString);
            dispatcher.WithIdempotency(configure);
            AddServices(dispatcher.Services);
        });

    private TestApp CreateMemoryApp(ClaimsPrincipal? user = null, bool withIdempotency = true) =>
        TestApp.Create(FeatureTypes.NestedIn(typeof(IdempotencyTestFeatures)), (dispatcher, _) =>
        {
            if (withIdempotency)
            {
                dispatcher.WithIdempotency().WithIdempotencyStore<MemoryIdempotencyStore>();
            }

            dispatcher.Services.AddSingleton(stored);
            dispatcher.Services.AddScoped<INoteWriter, NoNotes>();
            AddServices(dispatcher.Services);
        }, user);

    private void AddServices(IServiceCollection services)
    {
        services.AddSingleton(runs);
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
    }

    private static Task<List<string>> NotesAsync(TestApp app) =>
        app.QueryAsync(db => db.Notes.Select(note => note.Id).OrderBy(id => id).ToListAsync(CancellationToken));

    private sealed class NoNotes : INoteWriter
    {
        public Task AddAsync(string id, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
