using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.PipelineTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>A Web API: <see cref="DispatcherOptions.UseRequestScope"/>, where the outer scope is the HTTP request.</summary>
public sealed class RequestScopeTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_requests_of_one_http_request_share_its_scope()
    {
        await using var app = CreateWebApi();

        var first = await app.Dispatcher.SendAsync(new ScopeId.Request(), CancellationToken);
        var second = await app.Dispatcher.SendAsync(new ScopeId.Request(), CancellationToken);

        second.Id.Should().Be(first.Id);
    }

    [Fact]
    public async Task Without_UseRequestScope_every_request_gets_a_scope_of_its_own()
    {
        await using var app = TestApp.Create();

        var first = await app.Dispatcher.SendAsync(new ScopeId.Request(), CancellationToken);
        var second = await app.Dispatcher.SendAsync(new ScopeId.Request(), CancellationToken);

        second.Id.Should().NotBe(first.Id);
    }

    [Fact]
    public async Task A_handler_sees_the_user_of_the_http_request()
    {
        await using var app = CreateWebApi(Users.Admin);

        var response = await app.Dispatcher.SendAsync(new CurrentUserId.Request(), CancellationToken);

        response.Id.Should().Be("admin-1");
    }

    [Fact]
    public async Task The_policy_is_checked_against_the_user_of_the_http_request()
    {
        await using var app = CreateWebApi(Users.Anonymous);

        var send = () => app.Dispatcher.SendAsync(new AdminEcho.Request("hello"), CancellationToken);

        await send.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_command_after_a_reading_request_still_tracks_changes()
    {
        await using var app = CreateWebApi();

        await app.Dispatcher.SendAsync(new Tracking.Request(), CancellationToken);
        var response = await app.Dispatcher.SendAsync(new Tracking.Command(), CancellationToken);

        response.Behavior.Should().Be(QueryTrackingBehavior.TrackAll);
    }

    [Fact]
    public async Task The_changes_of_a_failed_command_are_not_saved_by_the_next_one()
    {
        await using var app = CreateWebApi();
        var failedId = Guid.NewGuid();
        var savedId = Guid.NewGuid();

        var fail = () => app.Dispatcher.SendAsync(new AddProbeThenFail.Command(failedId), CancellationToken);
        await fail.Should().ThrowAsync<InvalidOperationException>();
        await app.Dispatcher.SendAsync(new AddProbe.Command(savedId), CancellationToken);

        (await CountProbesAsync(app, failedId)).Should().Be(0);
        (await CountProbesAsync(app, savedId)).Should().Be(1);
    }

    [Fact]
    public async Task A_handler_still_cannot_send_another_request()
    {
        await using var app = CreateWebApi();

        var send = () => app.Dispatcher.SendAsync(new SendsAnotherRequest.Request(), CancellationToken);

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Handlers and Validators do not send Requests*");
    }

    private static TestApp CreateWebApi(ClaimsPrincipal? user = null) =>
        TestApp.Create(user, options => options.UseRequestScope());

    private static Task<int> CountProbesAsync(TestApp app, Guid id) =>
        app.QueryAsync(db => db.Probes.CountAsync(probe => probe.Id == id, CancellationToken));
}
