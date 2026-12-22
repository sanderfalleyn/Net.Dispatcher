using FluentValidation.Results;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher;

internal sealed class RequestDispatcher(IServiceScopeFactory scopeFactory, AuthenticationStateProvider authenticationStateProvider) : IDispatcher
{
    private static readonly AsyncLocal<bool> handling = new();

    public Task SendAsync(ICommand command, CancellationToken cancellationToken = default) =>
        SendAsync<NoResponse>(command, cancellationToken);

    public async Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (handling.Value) throw new InvalidOperationException($"{RequestNames.Of(request.GetType())} was sent while another Request was being handled. Handlers and Validators do not send Requests: put shared logic in a Query or a service instead.");

        handling.Value = true;
        await using var scope = await CreateScopeAsync();
        var runner = (RequestRunner<TResponse>)RequestRunners.For(request.GetType());
        return await runner.SendAsync(request, scope.ServiceProvider, cancellationToken);
    }

    public async Task<ValidationResult> ValidateAsync(object request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var scope = await CreateScopeAsync();
        return await RequestRunners.For(request.GetType()).ValidateAsync(request, scope.ServiceProvider, cancellationToken);
    }

    // The circuit's scope lives as long as the connection; every Request gets a fresh one.
    // AuthenticationStateProvider only exists in the circuit's scope, so the user is copied across.
    private async Task<AsyncServiceScope> CreateScopeAsync()
    {
        var authenticationState = await authenticationStateProvider.GetAuthenticationStateAsync();
        var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().Principal = authenticationState.User;
        return scope;
    }
}
