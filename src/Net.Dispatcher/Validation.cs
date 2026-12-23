namespace Net.Dispatcher;

/// <summary>One reason why a Request is invalid.</summary>
/// <param name="PropertyName">The property of the Request it is about, such as "Title" or "Address.Street"; empty for the Request as a whole.</param>
/// <param name="Message">The message for the user.</param>
public sealed record ValidationError(string PropertyName, string Message);

/// <summary>
/// Checks a Request before its Handler runs. The Dispatcher runs every validator of a Request and throws
/// <see cref="InvalidRequestException"/> with the errors of all of them. AddDispatcher registers every class in the
/// assembly that implements this interface; Net.Dispatcher.FluentValidation runs FluentValidation Validators through it.
/// </summary>
/// <typeparam name="TRequest">The Request it checks, or an interface or base class: it then checks every Request that has it.</typeparam>
public interface IRequestValidator<in TRequest>
{
    /// <summary>Checks <paramref name="request"/>.</summary>
    /// <param name="request">The Request to check.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The errors; empty when the Request is valid.</returns>
    Task<IReadOnlyList<ValidationError>> ValidateAsync(TRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Checks every Request, next to the validators of each Request such as FluentValidation's: for a rule that holds for
/// many Requests, such as DataAnnotations attributes. Add one with <see cref="DispatcherBuilder.WithValidation{TProvider}"/>;
/// an app may add several. The Dispatcher combines its errors with those of the validators in one
/// <see cref="InvalidRequestException"/>.
/// </summary>
public interface IValidationProvider
{
    /// <summary>Checks <paramref name="request"/>.</summary>
    /// <typeparam name="TRequest">The type of the Request.</typeparam>
    /// <param name="request">The Request to check.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The errors; empty when the Request is valid.</returns>
    Task<IReadOnlyList<ValidationError>> ValidateAsync<TRequest>(TRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The validators rejected the Request; thrown by the validation step. A Handler may throw it too, for a rule that
/// it can only check against the database.
/// </summary>
/// <param name="errors">Why the Request is invalid.</param>
public sealed class InvalidRequestException(IReadOnlyList<ValidationError> errors)
    : Exception($"The Request is invalid: {string.Join(" ", errors.Select(error => error.Message))}")
{
    /// <summary>Why the Request is invalid.</summary>
    public IReadOnlyList<ValidationError> Errors { get; } = errors;
}

/// <summary>
/// Runs a Request against the app's database: a Command in a transaction, a Request that only reads without one.
/// Choose one on the <see cref="DispatcherBuilder"/> that AddDispatcher returns, such as WithEntityFrameworkCore.
/// Without one, no Request gets a transaction.
/// </summary>
public interface ITransactionProvider
{
    /// <summary>Begins a transaction, runs <paramref name="command"/>, saves its changes and commits; rolls back when it throws.</summary>
    /// <typeparam name="TResponse">What the Command gives back.</typeparam>
    /// <param name="command">The rest of the pipeline, up to the Handler.</param>
    /// <param name="cancellationToken">Cancels the Command.</param>
    /// <returns>The Command's Response.</returns>
    Task<TResponse> RunCommandAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken);

    /// <summary>Runs <paramref name="read"/>, a Request that only reads, without saving anything.</summary>
    /// <typeparam name="TResponse">What the Request gives back.</typeparam>
    /// <param name="read">The rest of the pipeline, up to the Handler.</param>
    /// <param name="cancellationToken">Cancels the Request.</param>
    /// <returns>The Request's Response.</returns>
    Task<TResponse> RunReadAsync<TResponse>(Func<Task<TResponse>> read, CancellationToken cancellationToken);
}
