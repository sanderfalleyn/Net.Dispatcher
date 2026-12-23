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

/// <summary>
/// The Request conflicts with what happened since the user looked: someone else changed the data, or it is no longer in a
/// state that allows this. Throw it from a Handler; WithEntityFrameworkCore and WithNHibernate throw it when a concurrency
/// token shows that a row was changed.
/// </summary>
/// <param name="message">What conflicts, for the user, such as "The order was shipped already.".</param>
/// <param name="innerException">The exception of the database library, if there is one.</param>
public sealed class ConflictException(string message = "The data was changed in the meantime.", Exception? innerException = null)
    : Exception(message, innerException);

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
