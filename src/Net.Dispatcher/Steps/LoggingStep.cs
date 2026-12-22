using System.Diagnostics;
using FluentValidation;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Steps;

/// <summary>Logs the name and duration of every Request, and how it failed. Never logs its contents: they may hold personal data.</summary>
internal sealed class LoggingStep<TRequest, TResponse>(ILogger<IDispatcher> logger) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly string requestName = RequestNames.Of(typeof(TRequest));

    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await next();
            DispatcherLog.Handled(logger, requestName, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return response;
        }
        catch (Exception exception) when (exception is ValidationException or ForbiddenException or NotFoundException)
        {
            DispatcherLog.Rejected(logger, requestName, exception.GetType().Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        catch (Exception exception)
        {
            DispatcherLog.Failed(logger, exception, requestName, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            LoggedExceptions.Add(exception);
            throw;
        }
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
