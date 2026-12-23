using System.Security.Claims;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Net.Dispatcher.Http;

/// <summary>Writes a rejected Request as ProblemDetails; registered by AddDispatcherProblemDetails.</summary>
internal sealed class DispatcherExceptionHandler(IProblemDetailsService problemDetailsService) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (ProblemFor(exception, httpContext.User) is not { Status: { } status } problem) return false;

        httpContext.Response.StatusCode = status;
        await problemDetailsService.TryWriteAsync(new ProblemDetailsContext { HttpContext = httpContext, ProblemDetails = problem, Exception = exception });
        return true;
    }

    // As the middleware does by default for an exception that an IExceptionHandler handled, and also for a failure
    // that DiagnosticsStep has logged already.
    internal static bool SuppressDiagnostics(ExceptionHandlerSuppressDiagnosticsContext context) =>
        context.ExceptionHandledBy is ExceptionHandledType.ExceptionHandlerService || LoggedExceptions.Contains(context.Exception);

    // The message of a ForbiddenException names the Request type: it stays in the log, not in the response.
    private static ProblemDetails? ProblemFor(Exception exception, ClaimsPrincipal user) => exception switch
    {
        InvalidRequestException invalid => new HttpValidationProblemDetails(ErrorsPerField(invalid)) { Status = StatusCodes.Status400BadRequest },
        ForbiddenException when user.Identity is not { IsAuthenticated: true } => new ProblemDetails { Status = StatusCodes.Status401Unauthorized },
        ForbiddenException => new ProblemDetails { Status = StatusCodes.Status403Forbidden },
        NotFoundException notFound => new ProblemDetails { Status = StatusCodes.Status404NotFound, Detail = notFound.Message },
        ConflictException conflict => new ProblemDetails { Status = StatusCodes.Status409Conflict, Detail = conflict.Message },
        _ => null,
    };

    private static Dictionary<string, string[]> ErrorsPerField(InvalidRequestException exception) =>
        exception.Errors
            .GroupBy(error => error.PropertyName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(error => error.Message).ToArray(), StringComparer.Ordinal);
}
