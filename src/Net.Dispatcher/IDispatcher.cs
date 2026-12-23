
namespace Net.Dispatcher;

/// <summary>
/// The single entry point through which the UI sends every Request to its Handler.
/// Each call runs in its own DI scope, so a component never shares a DbContext with another call.
/// </summary>
public interface IDispatcher
{
    /// <summary>Sends a Command that gives nothing back.</summary>
    /// <exception cref="InvalidRequestException">A validator rejected the Command.</exception>
    /// <exception cref="ForbiddenException">The current user may not send the Command.</exception>
    Task SendAsync(ICommand command, CancellationToken cancellationToken = default);

    /// <summary>Sends a Request, or a Command that gives back a Response.</summary>
    /// <exception cref="InvalidRequestException">A validator rejected the Request.</exception>
    /// <exception cref="ForbiddenException">The current user may not send the Request.</exception>
    Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks authorization, every <see cref="IRequestAuthorizer{TRequest}"/> of <paramref name="request"/> included, and runs
    /// only its validators, without its Handler.
    /// Forms use it to show field errors before they submit.
    /// </summary>
    /// <exception cref="ForbiddenException">The current user may not send the Request.</exception>
    Task<IReadOnlyList<ValidationError>> ValidateAsync(object request, CancellationToken cancellationToken = default);
}
