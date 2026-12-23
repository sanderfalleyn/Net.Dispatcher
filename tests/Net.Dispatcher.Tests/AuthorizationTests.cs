using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.AuthorizationTestFeatures;
using static Net.Dispatcher.Tests.OwnProviderFeatures;
using static Net.Dispatcher.Tests.SharedAuthorizationTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>Authorization that depends on the data of the Request: an Authorizer per Request, a policy handler, or a provider of the app's own.</summary>
public sealed class AuthorizationTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_request_authorizer_lets_the_user_send_a_request_of_their_own()
    {
        await using var app = CreateApp(Users.Admin);

        var response = await app.Dispatcher.SendAsync(new ReadOwnNote.Request("admin-1", "hello"), CancellationToken);

        response.Text.Should().Be("hello");
    }

    [Fact]
    public async Task A_request_authorizer_refuses_a_request_of_someone_else()
    {
        await using var app = CreateApp(Users.Admin);

        var send = () => app.Dispatcher.SendAsync(new ReadOwnNote.Request("someone-else", "hello"), CancellationToken);

        await send.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_request_authorizer_runs_only_after_the_attributes_allowed_the_request()
    {
        await using var app = CreateApp(Users.Anonymous);

        var send = () => app.Dispatcher.SendAsync(new ReadOwnNote.Request("someone-else", "hello"), CancellationToken);

        await send.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_request_authorizer_runs_before_validation()
    {
        await using var app = CreateApp(Users.Admin);

        var send = () => app.Dispatcher.SendAsync(new ReadOwnNote.Request("someone-else", ""), CancellationToken);

        await send.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task ValidateAsync_runs_the_request_authorizers()
    {
        await using var app = CreateApp(Users.Admin);

        var validate = () => app.Dispatcher.ValidateAsync(new ReadOwnNote.Request("someone-else", ""), CancellationToken);

        await validate.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_policy_handler_gets_the_request_as_its_resource()
    {
        await using var app = CreateApp(Users.Admin);

        var own = await app.Dispatcher.SendAsync(new ReadNoteByPolicy.Request("admin-1"), CancellationToken);
        var someoneElses = () => app.Dispatcher.SendAsync(new ReadNoteByPolicy.Request("someone-else"), CancellationToken);

        own.OwnerId.Should().Be("admin-1");
        await someoneElses.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_provider_of_your_own_decides_instead_of_the_attributes()
    {
        await using var app = CreateAppWithOwnProvider(Users.Admin);

        var withoutAttribute = await app.Dispatcher.SendAsync(new ReadNote.Request("admin-1"), CancellationToken);
        var adminOfSomeoneElse = () => app.Dispatcher.SendAsync(new ReadAsAdmin.Request("someone-else"), CancellationToken);

        withoutAttribute.OwnerId.Should().Be("admin-1");
        await adminOfSomeoneElse.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_request_authorizer_runs_after_a_provider_of_your_own()
    {
        await using var app = CreateAppWithOwnProvider(Users.Admin);

        await app.Dispatcher.SendAsync(new EditNote.Command("admin-1", Locked: false), CancellationToken);
        var editLocked = () => app.Dispatcher.SendAsync(new EditNote.Command("admin-1", Locked: true), CancellationToken);

        await editLocked.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public void With_a_provider_of_your_own_a_request_needs_no_authorization_attribute()
    {
        var withProvider = () => new ServiceCollection().AddDispatcher(OwnProviderFeatures.Types, options => options.AuthorizeWith<OwnerAuthorization>());
        var withAttributes = () => new ServiceCollection().AddDispatcher(OwnProviderFeatures.Types);

        withProvider.Should().NotThrow();
        withAttributes.Should().Throw<InvalidOperationException>().WithMessage("*ReadNote.Request has neither*");
    }

    [Fact]
    public void A_second_authorization_provider_is_refused()
    {
        var options = new DispatcherOptions().AuthorizeWith<OwnerAuthorization>();

        var again = () => options.AuthorizeWith<OwnerAuthorization>();

        again.Should().Throw<InvalidOperationException>().WithMessage("*already authorizes with OwnerAuthorization*");
    }

    [Theory]
    [InlineData("17", false)]
    [InlineData("18", true)]
    public async Task An_attribute_with_a_requirement_of_its_own_counts(string age, bool isAllowed)
    {
        await using var app = CreateSharedApp(new Claim("age", age));

        var send = () => app.Dispatcher.SendAsync(new BuyWine.Command(), CancellationToken);

        await ExpectAsync(send, isAllowed);
    }

    [Fact]
    public async Task A_requirement_needs_no_authorize_attribute_next_to_it()
    {
        await using var app = CreateSharedApp();

        var monday = () => app.Dispatcher.SendAsync(new MondayOffer.Command(), CancellationToken);
        var sunday = () => app.Dispatcher.SendAsync(new SundayOffer.Command(), CancellationToken);

        await ExpectAsync(monday, isAllowed: true);
        await ExpectAsync(sunday, isAllowed: false);
    }

    [Theory]
    [InlineData("ours", false, true)]
    [InlineData("theirs", false, false)]
    [InlineData("ours", true, false)]
    public async Task An_authorizer_for_an_interface_and_a_generic_one_check_every_request_that_has_it(string tenant, bool locked, bool isAllowed)
    {
        await using var app = CreateSharedApp(new Claim("tenant", "ours"));

        var send = () => app.Dispatcher.SendAsync(new EditInvoice.Command(tenant, locked), CancellationToken);

        await ExpectAsync(send, isAllowed);
    }

    [Fact]
    public void An_authorizer_that_could_never_run_is_a_problem()
    {
        var checks = RequestChecks.Of([typeof(StructRequest), typeof(EveryLockable), typeof(Pairs<,>)]);

        checks.Problems.Should().HaveCount(2);
        checks.Problems.Should().ContainSingle(problem => problem.Contains("cannot check AuthorizationTests.StructRequest, because that is a struct", StringComparison.Ordinal));
        checks.Problems.Should().ContainSingle(problem => problem.Contains("class Check<TRequest> : IRequestAuthorizer<TRequest>", StringComparison.Ordinal));
    }

    private static Task ExpectAsync(Func<Task> send, bool isAllowed) =>
        isAllowed ? send.Should().NotThrowAsync() : send.Should().ThrowAsync<ForbiddenException>();

    private static TestApp CreateSharedApp(params Claim[] claims) =>
        TestApp.Create(FeatureTypes.NestedIn(typeof(SharedAuthorizationTestFeatures)), (dispatcher, _) => dispatcher.Services
            .AddSingleton<IAuthorizationHandler, MinimumAgeHandler>()
            .AddSingleton<IAuthorizationHandler, OnlyOnHandler>(), new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")));

    private static TestApp CreateApp(ClaimsPrincipal user) =>
        TestApp.Create(AuthorizationTestFeatures.Types, (dispatcher, _) =>
        {
            dispatcher.WithFluentValidation();
            dispatcher.Services.AddAuthorizationCore(options => options.AddPolicy(ReadNoteByPolicy.Policy, policy => policy.AddRequirements(new ReadNoteByPolicy.OwnerRequirement())));
            dispatcher.Services.AddSingleton<IAuthorizationHandler, ReadNoteByPolicy.OwnerHandler>();
        }, user);

    private static TestApp CreateAppWithOwnProvider(ClaimsPrincipal user) =>
        TestApp.Create(OwnProviderFeatures.Types, (_, _) => { }, user, options => options.AuthorizeWith<OwnerAuthorization>());

    private readonly record struct StructRequest(bool Locked) : IRequest<int>, ILockable;

    private sealed class EveryLockable : IRequestAuthorizer<ILockable>
    {
        public Task<bool> IsAllowedAsync(ILockable request, CancellationToken cancellationToken) => Task.FromResult(!request.Locked);
    }

    private sealed class Pairs<TFirst, TSecond> : IRequestAuthorizer<(TFirst First, TSecond Second)>
    {
        public Task<bool> IsAllowedAsync((TFirst First, TSecond Second) request, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
