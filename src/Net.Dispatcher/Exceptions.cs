namespace Net.Dispatcher;

/// <summary>
/// The current user may not send this Request: the authorization provider or an <see cref="IRequestAuthorizer{TRequest}"/>
/// refused it. Thrown by the authorization step.
/// </summary>
/// <param name="requestType">The type of the Request the user may not send.</param>
public sealed class ForbiddenException(Type requestType)
    : Exception($"The current user may not send {RequestNames.Of(requestType)}.");

/// <summary>A Handler could not find what the Request refers to. Throw it from a Handler.</summary>
/// <param name="entity">What was not found, such as "Order".</param>
/// <param name="key">The key that was looked for.</param>
public sealed class NotFoundException(string entity, object key)
    : Exception($"{entity} '{key}' was not found.");

/// <summary>Tells an error boundary whether the Dispatcher already logged an exception, so it is not logged twice.</summary>
public static class LoggedExceptions
{
    private const string Key = "Net.Dispatcher.Logged";

    /// <summary>Whether the Dispatcher logged <paramref name="exception"/> as a failed Request.</summary>
    public static bool Contains(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Data.Contains(Key);
    }

    internal static void Add(Exception exception) => exception.Data[Key] = true;
}
