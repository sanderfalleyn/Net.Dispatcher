using Microsoft.EntityFrameworkCore;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.PipelineTestFeatures;

namespace Net.Dispatcher.Tests;

public sealed class PipelineTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_dispatcher_saves_and_commits_a_command()
    {
        await using var app = TestApp.Create();
        var id = Guid.NewGuid();

        await app.Dispatcher.SendAsync(new AddProbe.Command(id), CancellationToken);

        (await CountProbesAsync(app, id)).Should().Be(1);
    }

    [Fact]
    public async Task A_handler_that_saves_itself_is_committed()
    {
        await using var app = TestApp.Create();
        var id = Guid.NewGuid();

        await app.Dispatcher.SendAsync(new InsertProbe.Command(id, FailAfterInsert: false), CancellationToken);

        (await CountProbesAsync(app, id)).Should().Be(1);
    }

    [Fact]
    public async Task A_failing_command_is_rolled_back_even_after_it_saved()
    {
        await using var app = TestApp.Create();
        var id = Guid.NewGuid();

        var send = () => app.Dispatcher.SendAsync(new InsertProbe.Command(id, FailAfterInsert: true), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>();
        (await CountProbesAsync(app, id)).Should().Be(0);
    }

    [Fact]
    public async Task An_invalid_request_is_rejected_before_its_handler()
    {
        await using var app = TestApp.Create();

        var send = () => app.Dispatcher.SendAsync(new Echo.Request(""), CancellationToken);

        (await send.Should().ThrowAsync<InvalidRequestException>())
            .Which.Errors.Should().ContainSingle(error => error.PropertyName == nameof(Echo.Request.Text));
    }

    [Fact]
    public async Task A_valid_request_reaches_its_handler()
    {
        await using var app = TestApp.Create();

        var response = await app.Dispatcher.SendAsync(new Echo.Request("hello"), CancellationToken);

        response.Text.Should().Be("hello");
    }

    [Fact]
    public async Task Authorization_runs_before_validation()
    {
        await using var app = TestApp.Create(Users.Anonymous);

        var send = () => app.Dispatcher.SendAsync(new AdminEcho.Request(""), CancellationToken);

        await send.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task An_authorized_user_passes_the_policy()
    {
        await using var app = TestApp.Create(Users.Admin);

        var response = await app.Dispatcher.SendAsync(new AdminEcho.Request("hello"), CancellationToken);

        response.Text.Should().Be("hello");
    }

    [Fact]
    public async Task A_handler_sees_the_user_of_the_circuit()
    {
        await using var app = TestApp.Create(Users.Admin);

        var response = await app.Dispatcher.SendAsync(new CurrentUserId.Request(), CancellationToken);

        response.Id.Should().Be("admin-1");
    }

    [Fact]
    public async Task A_handler_cannot_send_another_request()
    {
        await using var app = TestApp.Create();

        var send = () => app.Dispatcher.SendAsync(new SendsAnotherRequest.Request(), CancellationToken);

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Handlers and Validators do not send Requests*");
    }

    [Fact]
    public async Task A_reading_request_does_not_track_changes()
    {
        await using var app = TestApp.Create();

        var response = await app.Dispatcher.SendAsync(new Tracking.Request(), CancellationToken);

        response.Behavior.Should().Be(QueryTrackingBehavior.NoTracking);
    }

    [Fact]
    public async Task A_command_tracks_changes()
    {
        await using var app = TestApp.Create();

        var response = await app.Dispatcher.SendAsync(new Tracking.Command(), CancellationToken);

        response.Behavior.Should().Be(QueryTrackingBehavior.TrackAll);
    }

    [Fact]
    public async Task ValidateAsync_runs_only_the_validators()
    {
        await using var app = TestApp.Create();

        var result = await app.Dispatcher.ValidateAsync(new Echo.Request(""), CancellationToken);

        result.Should().ContainSingle(error => error.PropertyName == nameof(Echo.Request.Text));
    }

    [Fact]
    public async Task ValidateAsync_checks_authorization_first()
    {
        await using var app = TestApp.Create(Users.Anonymous);

        var validate = () => app.Dispatcher.ValidateAsync(new AdminEcho.Request(""), CancellationToken);

        await validate.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task A_failed_request_is_marked_as_logged()
    {
        await using var app = TestApp.Create();

        var send = () => app.Dispatcher.SendAsync(new InsertProbe.Command(Guid.NewGuid(), FailAfterInsert: true), CancellationToken);

        var exception = (await send.Should().ThrowAsync<InvalidOperationException>()).Which;

        LoggedExceptions.Contains(exception).Should().BeTrue();
    }

    private static Task<int> CountProbesAsync(TestApp app, Guid id) =>
        app.QueryAsync(db => db.Probes.CountAsync(probe => probe.Id == id, CancellationToken));
}
