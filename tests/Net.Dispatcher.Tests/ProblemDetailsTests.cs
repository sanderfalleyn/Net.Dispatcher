using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

public sealed class ProblemDetailsTests
{
    [Fact]
    public async Task An_invalid_request_becomes_400_with_the_errors_per_field()
    {
        var exception = new InvalidRequestException([new ValidationError("Title", "Title is required."), new ValidationError("Title", "Title is too short.")]);

        var (handled, context) = await HandleAsync(exception, Users.Anonymous);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        Body(context).GetProperty("errors").GetProperty("Title").EnumerateArray().Select(error => error.GetString())
            .Should().Equal("Title is required.", "Title is too short.");
    }

    [Fact]
    public async Task A_forbidden_exception_becomes_401_for_an_anonymous_user()
    {
        var (handled, context) = await HandleAsync(new ForbiddenException(typeof(PipelineTestFeatures.AdminEcho.Request)), Users.Anonymous);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task A_forbidden_exception_becomes_403_for_a_signed_in_user_without_naming_the_request()
    {
        var (handled, context) = await HandleAsync(new ForbiddenException(typeof(PipelineTestFeatures.AdminEcho.Request)), Users.Admin);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        Body(context).GetRawText().Should().NotContain("AdminEcho");
    }

    [Fact]
    public async Task A_not_found_exception_becomes_404()
    {
        var (handled, context) = await HandleAsync(new NotFoundException("Order", 42), Users.Admin);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        Body(context).GetProperty("detail").GetString().Should().Be("Order '42' was not found.");
    }

    [Fact]
    public async Task A_conflict_becomes_409()
    {
        var (handled, context) = await HandleAsync(new ConflictException("The order was shipped already."), Users.Admin);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        Body(context).GetProperty("detail").GetString().Should().Be("The order was shipped already.");
    }

    [Fact]
    public async Task Any_other_exception_is_left_to_the_next_handler()
    {
        var (handled, _) = await HandleAsync(new InvalidOperationException("Something broke."), Users.Admin);

        handled.Should().BeFalse();
    }

    [Fact]
    public async Task The_middleware_does_not_log_a_failure_again_that_the_dispatcher_logged()
    {
        await using var services = new ServiceCollection().AddDispatcherProblemDetails().BuildServiceProvider();
        var suppress = services.GetRequiredService<IOptions<ExceptionHandlerOptions>>().Value.SuppressDiagnosticsCallback!;
        var logged = new InvalidOperationException("Logged by the Dispatcher.");
        LoggedExceptions.Add(logged);

        suppress(Diagnostics(logged, ExceptionHandledType.ProblemDetailsService)).Should().BeTrue();
        suppress(Diagnostics(new InvalidOperationException("Not logged."), ExceptionHandledType.ProblemDetailsService)).Should().BeFalse();
        suppress(Diagnostics(new NotFoundException("Order", 42), ExceptionHandledType.ExceptionHandlerService)).Should().BeTrue();
    }

    private static async Task<(bool Handled, HttpContext Context)> HandleAsync(Exception exception, ClaimsPrincipal user)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddDispatcherProblemDetails()
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services, User = user };
        context.Response.Body = new MemoryStream();

        var handler = services.GetServices<IExceptionHandler>().Single();
        var handled = await handler.TryHandleAsync(context, exception, TestContext.Current.CancellationToken);
        return (handled, context);
    }

    private static ExceptionHandlerSuppressDiagnosticsContext Diagnostics(Exception exception, ExceptionHandledType handledBy) =>
        new() { HttpContext = new DefaultHttpContext(), Exception = exception, ExceptionHandledBy = handledBy };

    private static JsonElement Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return JsonDocument.Parse(context.Response.Body).RootElement;
    }
}
