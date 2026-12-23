using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

public sealed class StartupCheckTests
{
    [Fact]
    public void The_test_features_pass_the_checks()
    {
        var register = () => new ServiceCollection().AddDispatcher(PipelineTestFeatures.Types);

        register.Should().NotThrow();
    }

    [Fact]
    public void A_request_without_a_handler_is_reported()
    {
        var problems = RequestCatalog.FindProblems([typeof(BrokenFeatures.NoHandler.Request)]);

        problems.Should().ContainSingle().Which.Should().Contain("NoHandler.Request has no Handler");
    }

    [Fact]
    public void A_request_with_two_handlers_is_reported()
    {
        var problems = RequestCatalog.FindProblems(
            [typeof(BrokenFeatures.TwoHandlers.Request), typeof(BrokenFeatures.TwoHandlers.Handler), typeof(BrokenFeatures.TwoHandlers.OtherHandler)]);

        problems.Should().ContainSingle().Which.Should().Contain("has 2 Handlers");
    }

    [Fact]
    public void A_command_with_a_reading_handler_is_reported()
    {
        var problems = RequestCatalog.FindProblems(
            [typeof(BrokenFeatures.WrongHandlerKind.Command), typeof(BrokenFeatures.WrongHandlerKind.Handler)]);

        problems.Should().ContainSingle().Which.Should().Contain("Expected a class implementing ICommandHandler<WrongHandlerKind.Command>");
    }

    [Fact]
    public void A_request_without_an_authorization_attribute_is_reported()
    {
        var problems = RequestCatalog.FindProblems(
            [typeof(BrokenFeatures.NoAuthorization.Request), typeof(BrokenFeatures.NoAuthorization.Handler)]);

        problems.Should().ContainSingle().Which.Should().Contain("neither [Authorize] nor [AllowAnonymous]");
    }

    [Fact]
    public void AddDispatcher_refuses_to_start_and_lists_every_problem()
    {
        var register = () => new ServiceCollection().AddDispatcher(
            [typeof(BrokenFeatures.NoHandler.Request), typeof(BrokenFeatures.NoAuthorization.Request), typeof(BrokenFeatures.NoAuthorization.Handler)]);

        register.Should().Throw<InvalidOperationException>()
            .WithMessage("*NoHandler.Request has no Handler*")
            .WithMessage("*NoAuthorization.Request has neither*");
    }

    [Fact]
    public void AddDispatcher_registers_a_class_named_Query_as_itself()
    {
        var services = new ServiceCollection().AddDispatcher([typeof(OpenProbesQuery)]).Services;

        services.Should().Contain(service => service.ServiceType == typeof(OpenProbesQuery) && service.Lifetime == ServiceLifetime.Scoped);
    }

    [Fact]
    public async Task A_request_named_Query_is_no_service()
    {
        // The app validates its services when it is built, and nothing could give this one its id.
        await using var app = TestApp.Create([typeof(GetProbeQuery), typeof(GetProbeHandler)], (_, _) => { });

        var response = await app.Dispatcher.SendAsync(new GetProbeQuery(7), TestContext.Current.CancellationToken);

        response.Should().Be(7);
    }

    [Fact]
    public void AddDispatcher_is_called_once()
    {
        var services = new ServiceCollection();
        services.AddDispatcher([]);

        var again = () => services.AddDispatcher([]);

        again.Should().Throw<InvalidOperationException>().WithMessage("AddDispatcher was called already*options.AddAssembly(assembly)*");
    }

    [Fact]
    public void AddAssembly_adds_the_features_of_another_assembly()
    {
        // The Features of this one are found, since the broken ones among them are.
        var register = () => new ServiceCollection().AddDispatcher(typeof(IDispatcher).Assembly, options => options.AddAssembly(typeof(BrokenFeatures).Assembly));

        register.Should().Throw<InvalidOperationException>().WithMessage("*NoHandler.Request has no Handler*");
    }

    public sealed class OpenProbesQuery;

    [AllowAnonymous]
    public sealed record GetProbeQuery(int Id) : IRequest<int>;

    public sealed class GetProbeHandler : IRequestHandler<GetProbeQuery, int>
    {
        public Task<int> HandleAsync(GetProbeQuery request, CancellationToken cancellationToken) => Task.FromResult(request.Id);
    }
}

/// <summary>Requests that break the startup checks on purpose. Never registered in a TestApp.</summary>
public static class BrokenFeatures
{
    public static class NoHandler
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        public sealed record Response;
    }

    public static class TwoHandlers
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        public sealed record Response;

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult(new Response());
        }

        public sealed class OtherHandler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult(new Response());
        }
    }

    public static class WrongHandlerKind
    {
        [AllowAnonymous]
        public sealed record Command : ICommand;

        public sealed class Handler : IRequestHandler<Command, NoResponse>
        {
            public Task<NoResponse> HandleAsync(Command request, CancellationToken cancellationToken) => Task.FromResult(default(NoResponse));
        }
    }

    public static class NoAuthorization
    {
        public sealed record Request : IRequest<Response>;

        public sealed record Response;

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult(new Response());
        }
    }
}
