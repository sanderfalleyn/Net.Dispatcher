namespace Net.Dispatcher.Steps;

/// <summary>Checks the [Authorize] or [AllowAnonymous] of the Request. Throws <see cref="ForbiddenException"/>.</summary>
internal sealed class AuthorizationStep<TRequest, TResponse>(RequestAuthorizer authorizer) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(typeof(TRequest));
        return await next();
    }
}
