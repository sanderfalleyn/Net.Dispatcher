namespace Net.Dispatcher;

/// <summary>Carries out a Request that only reads.</summary>
/// <typeparam name="TRequest">The Request it carries out.</typeparam>
/// <typeparam name="TResponse">What it gives back.</typeparam>
public interface IRequestHandler<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <summary>Carries out <paramref name="request"/>.</summary>
    Task<TResponse> HandleAsync(TRequest request, CancellationToken cancellationToken);
}

/// <summary>Carries out a Command that gives back a Response.</summary>
/// <typeparam name="TCommand">The Command it carries out.</typeparam>
/// <typeparam name="TResponse">What it gives back.</typeparam>
public interface ICommandHandler<in TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    /// <summary>Carries out <paramref name="command"/>. The Dispatcher saves the changes and commits afterwards.</summary>
    Task<TResponse> HandleAsync(TCommand command, CancellationToken cancellationToken);
}

/// <summary>Carries out a Command that gives nothing back.</summary>
/// <typeparam name="TCommand">The Command it carries out.</typeparam>
public interface ICommandHandler<in TCommand>
    where TCommand : ICommand
{
    /// <summary>Carries out <paramref name="command"/>. The Dispatcher saves the changes and commits afterwards.</summary>
    Task HandleAsync(TCommand command, CancellationToken cancellationToken);
}
