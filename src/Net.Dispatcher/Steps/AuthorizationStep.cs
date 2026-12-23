namespace Net.Dispatcher.Steps;

/// <summary>Asks the authorization provider, then every <see cref="IRequestAuthorizer{TRequest}"/> of the Request. Throws <see cref="ForbiddenException"/>.</summary>
internal sealed class AuthorizationStep<TRequest, TResponse>(IAuthorizationProvider provider, IEnumerable<IRequestAuthorizer<TRequest>> authorizers)
    : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        await RequestAuthorization.AuthorizeAsync(request, provider, authorizers, cancellationToken);
        return await next();
    }
}

internal static class RequestAuthorization
{
    public static async Task AuthorizeAsync<TRequest>(TRequest request, IAuthorizationProvider provider, IEnumerable<IRequestAuthorizer<TRequest>> authorizers, CancellationToken cancellationToken)
    {
        if (!await provider.IsAllowedAsync(request, cancellationToken)) throw new ForbiddenException(typeof(TRequest));

        foreach (var authorizer in authorizers)
        {
            if (!await authorizer.IsAllowedAsync(request, cancellationToken)) throw new ForbiddenException(typeof(TRequest));
        }
    }
}
