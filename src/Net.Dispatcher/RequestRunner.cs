using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Steps;

namespace Net.Dispatcher;

// The Dispatcher only knows a Request's runtime type. A runner is the bridge to the
// generic world: one instance per Request type, created once and cached.
internal abstract class RequestRunner
{
    public abstract Task<IReadOnlyList<ValidationError>> ValidateAsync(object request, IServiceProvider services, CancellationToken cancellationToken);
}

internal abstract class RequestRunner<TResponse> : RequestRunner
{
    public abstract Task<TResponse> SendAsync(IRequest<TResponse> request, IServiceProvider services, CancellationToken cancellationToken);
}

internal abstract class RequestRunner<TRequest, TResponse> : RequestRunner<TResponse>
    where TRequest : IRequest<TResponse>
{
    public sealed override Task<TResponse> SendAsync(IRequest<TResponse> request, IServiceProvider services, CancellationToken cancellationToken)
    {
        var typedRequest = (TRequest)request;
        var next = () => HandleAsync(typedRequest, services, cancellationToken);

        // Steps are registered outermost first, so the chain is built from the inside out.
        foreach (var step in services.GetServices<IPipelineStep<TRequest, TResponse>>().Reverse())
        {
            var inner = next;
            next = () => step.HandleAsync(typedRequest, inner, cancellationToken);
        }

        return next();
    }

    public sealed override async Task<IReadOnlyList<ValidationError>> ValidateAsync(object request, IServiceProvider services, CancellationToken cancellationToken)
    {
        var typedRequest = (TRequest)request;
        await RequestAuthorization.AuthorizeAsync(typedRequest, services.GetRequiredService<IAuthorizationProvider>(), services.GetServices<IRequestAuthorizer<TRequest>>(), cancellationToken);
        return await RequestValidation.ValidateAsync(typedRequest, services.GetServices<IRequestValidator<TRequest>>(), services.GetServices<IValidationProvider>(), cancellationToken);
    }

    protected abstract Task<TResponse> HandleAsync(TRequest request, IServiceProvider services, CancellationToken cancellationToken);
}

internal sealed class ReadRunner<TRequest, TResponse> : RequestRunner<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    protected override Task<TResponse> HandleAsync(TRequest request, IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<IRequestHandler<TRequest, TResponse>>().HandleAsync(request, cancellationToken);
}

internal sealed class CommandRunner<TCommand, TResponse> : RequestRunner<TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    protected override Task<TResponse> HandleAsync(TCommand command, IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<ICommandHandler<TCommand, TResponse>>().HandleAsync(command, cancellationToken);
}

internal sealed class CommandWithoutResponseRunner<TCommand> : RequestRunner<TCommand, NoResponse>
    where TCommand : ICommand
{
    protected override async Task<NoResponse> HandleAsync(TCommand command, IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<ICommandHandler<TCommand>>().HandleAsync(command, cancellationToken);
        return default;
    }
}

internal static class RequestRunners
{
    private static readonly ConcurrentDictionary<Type, RequestRunner> runners = new();

    public static RequestRunner For(Type requestType) => runners.GetOrAdd(requestType, Create);

    private static RequestRunner Create(Type requestType)
    {
        var shape = RequestShape.Of(requestType)
            ?? throw new ArgumentException($"{requestType} is not a Request: it must implement IRequest<TResponse> exactly once.", nameof(requestType));

        var runnerType = shape.Kind switch
        {
            RequestKind.Read => typeof(ReadRunner<,>).MakeGenericType(requestType, shape.ResponseType),
            RequestKind.Command => typeof(CommandRunner<,>).MakeGenericType(requestType, shape.ResponseType),
            RequestKind.CommandWithoutResponse => typeof(CommandWithoutResponseRunner<>).MakeGenericType(requestType),
            _ => throw new InvalidOperationException($"Unknown request kind {shape.Kind}."),
        };

        return (RequestRunner)Activator.CreateInstance(runnerType)!;
    }
}
