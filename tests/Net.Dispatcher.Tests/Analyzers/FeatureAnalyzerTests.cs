using Microsoft.CodeAnalysis;
using Net.Dispatcher.Analyzers;

namespace Net.Dispatcher.Tests.Analyzers;

/// <summary>Net.Dispatcher.Analyzers: the rules DISP001 to DISP005.</summary>
public sealed class FeatureAnalyzerTests
{
    private const string ReadHandler = """
        public sealed class Handler : IRequestHandler<Request, int>
        {
            public Task<int> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult(1);
        }
        """;

    private const string CommandHandler = """
        public sealed class Handler : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    [Theory]
    [InlineData("[Authorize] public sealed record Request : IRequest<int>;" + ReadHandler)]
    [InlineData("[AllowAnonymous] public sealed record Command : ICommand;" + CommandHandler)]
    [InlineData("[Authorize] public abstract record Base; public sealed record Request : Base, IRequest<int>;" + ReadHandler)]
    [InlineData("public abstract record Request : IRequest<int>;")]
    [InlineData("public sealed record Request<T> : IRequest<T>;")]
    [InlineData("public sealed record Response(int Id);")]
    [InlineData("[OnlyOnMonday] public sealed record Request : IRequest<int>;" + ReadHandler + "public sealed class OnlyOnMondayAttribute : System.Attribute, IAuthorizationRequirementData { public System.Collections.Generic.IEnumerable<IAuthorizationRequirement> GetRequirements() => []; }")]
    [InlineData("[Authorize] public sealed record Request : IRequest<(int Id, string Name)>; public sealed class Handler : IRequestHandler<Request, (int, string)> { public Task<(int, string)> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult((1, \"a\")); }")]
    public async Task A_complete_feature_is_fine(string members) => (await DiagnosticsAsync(members)).Should().BeEmpty();

    [Theory]
    [InlineData("[Authorize] public sealed record Request(int Id) : IRequest<string>;", "Feature.Request has no Handler: add a class that implements IRequestHandler<Feature.Request, string>")]
    [InlineData("[Authorize] public sealed record Command : ICommand;", "Feature.Command has no Handler: add a class that implements ICommandHandler<Feature.Command>")]
    [InlineData("[Authorize] public sealed record Command : ICommand<int>;", "Feature.Command has no Handler: add a class that implements ICommandHandler<Feature.Command, int>")]
    public async Task DISP001_a_request_without_a_handler(string members, string message)
    {
        var diagnostic = (await DiagnosticsAsync(members)).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("DISP001");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Be(message);
    }

    [Fact]
    public async Task DISP001_names_a_handler_of_the_wrong_kind()
    {
        var diagnostics = await DiagnosticsAsync("""
            [Authorize] public sealed record Request : ICommand<int>;
            """ + ReadHandler);

        diagnostics.Should().ContainSingle().Which.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Should().EndWith("ICommandHandler<Feature.Request, int>, instead of Feature.Handler : IRequestHandler<Feature.Request, int>");
    }

    [Fact]
    public async Task DISP002_a_request_with_two_handlers()
    {
        var diagnostics = await DiagnosticsAsync("[Authorize] public sealed record Request : IRequest<int>;" + ReadHandler + ReadHandler.Replace("class Handler", "class Second", StringComparison.Ordinal));

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("DISP002");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().StartWith("Feature.Request has 2 Handlers (").And.Contain("Feature.Second");
    }

    [Fact]
    public async Task DISP003_a_request_without_authorization()
    {
        var diagnostics = await DiagnosticsAsync("public sealed record Request : IRequest<int>;" + ReadHandler);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("DISP003");
        diagnostic.Location.SourceSpan.Length.Should().Be("Request".Length);
    }

    [Fact]
    public async Task DISP003_is_silent_with_an_authorization_provider_of_the_projects_own()
    {
        var diagnostics = await DiagnosticsAsync("public sealed record Request : IRequest<int>;" + ReadHandler + """
            public sealed class Provider : IAuthorizationProvider
            {
                public Task<bool> IsAllowedAsync<TRequest>(TRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[Authorize] public sealed record Command : ICommand; public sealed class Handler(IDispatcher dispatcher) : ICommandHandler<Command> { public Task HandleAsync(Command command, CancellationToken cancellationToken) => dispatcher.SendAsync(command, cancellationToken); }")]
    [InlineData("public sealed record Done : IEvent; public sealed class Handler(IDispatcher dispatcher) : IEventHandler<Done> { public Task HandleAsync(Done done, CancellationToken cancellationToken) => dispatcher.ValidateAsync(done, cancellationToken); }")]
    public async Task DISP004_a_handler_that_sends_requests(string members)
    {
        var diagnostic = (await DiagnosticsAsync(members)).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("DISP004");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().StartWith("Feature.Handler runs while");
    }

    [Fact]
    public async Task DISP004_a_FluentValidation_validator_that_sends_requests()
    {
        var diagnostics = await DiagnosticsAsync("[Authorize] public sealed record Request : IRequest<int>;" + ReadHandler + """
            public sealed class Validator(IDispatcher dispatcher) : FluentValidation.AbstractValidator<Request>
            {
                public IDispatcher Dispatcher => dispatcher;
            }
            """);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("DISP004");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().StartWith("Feature.Validator runs while");
    }

    [Fact]
    public async Task DISP005_an_event_without_a_handler_is_a_suggestion()
    {
        var diagnostic = (await DiagnosticsAsync("public sealed record Done(int Id) : IEvent;")).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("DISP005");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Info);
    }

    [Fact]
    public async Task A_project_without_the_dispatcher_is_left_alone() =>
        (await AnalyzerRun.DiagnosticsAsync(new FeatureAnalyzer(), "public interface IRequest<T>; public sealed class Request : IRequest<int>;")).Should().BeEmpty();

    private static Task<IReadOnlyList<Diagnostic>> DiagnosticsAsync(string members) =>
        AnalyzerRun.DiagnosticsAsync(new FeatureAnalyzer(), $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Authorization;
            using Net.Dispatcher;

            public static class Feature
            {
                {{members}}
            }
            """, AnalyzerRun.AllReferences);
}
