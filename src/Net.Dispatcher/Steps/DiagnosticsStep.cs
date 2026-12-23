using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Steps;

/// <summary>
/// The outermost step: a span and a measurement of every Request, and a log of its name, duration and how it failed.
/// Never records its contents: they may hold personal data.
/// </summary>
internal sealed class DiagnosticsStep<TRequest, TResponse>(ILogger<IDispatcher> logger, DispatcherMetrics metrics) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly string requestName = RequestNames.Of(typeof(TRequest));
    private static readonly string requestKind = RequestShape.Of(typeof(TRequest)) is { IsCommand: true } ? "command" : "query";

    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Source.StartActivity(requestName);
        activity?.SetTag(Telemetry.RequestName, requestName);
        activity?.SetTag(Telemetry.RequestKind, requestKind);

        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await next();
            var elapsed = Stopwatch.GetElapsedTime(started);
            DispatcherLog.Handled(logger, requestName, elapsed.TotalMilliseconds);
            Record(activity, elapsed, "success", errorType: null);
            return response;
        }
        catch (Exception exception) when (OutcomeOfRejection(exception) is { } outcome)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            DispatcherLog.Rejected(logger, requestName, exception.GetType().Name, elapsed.TotalMilliseconds);
            Record(activity, elapsed, outcome, errorType: null);
            throw;
        }
        catch (Exception exception)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            DispatcherLog.Failed(logger, exception, requestName, elapsed.TotalMilliseconds);
            LoggedExceptions.Add(exception);
            Telemetry.Fail(activity, exception);
            Record(activity, elapsed, "failed", exception.GetType().FullName);
            throw;
        }
    }

    // A rejection is an answer to the user, not a failure of the app: the span keeps an unset status.
    private static string? OutcomeOfRejection(Exception exception) => exception switch
    {
        InvalidRequestException => "invalid",
        ForbiddenException => "forbidden",
        NotFoundException => "not_found",
        ConflictException => "conflict",
        _ => null,
    };

    private void Record(Activity? activity, TimeSpan elapsed, string outcome, string? errorType)
    {
        activity?.SetTag(Telemetry.Outcome, outcome);

        var tags = new TagList
        {
            { Telemetry.RequestName, requestName },
            { Telemetry.RequestKind, requestKind },
            { Telemetry.Outcome, outcome },
        };
        if (errorType is not null)
        {
            tags.Add(Telemetry.ErrorType, errorType);
        }

        metrics.RequestDuration.Record(elapsed.TotalSeconds, tags);
    }
}

internal static partial class DispatcherLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "{Request} handled in {ElapsedMilliseconds:0} ms")]
    public static partial void Handled(ILogger logger, string request, double elapsedMilliseconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Request} rejected with {Reason} after {ElapsedMilliseconds:0} ms")]
    public static partial void Rejected(ILogger logger, string request, string reason, double elapsedMilliseconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Request} failed after {ElapsedMilliseconds:0} ms")]
    public static partial void Failed(ILogger logger, Exception exception, string request, double elapsedMilliseconds);
}
