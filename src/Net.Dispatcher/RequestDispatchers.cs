using System.Security.Claims;
using FluentValidation.Results;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher;

/// <summary>What both modes share: the guard against nested Requests and the hand-off to the Request's runner.</summary>
internal abstract class RequestDispatcher : IDispatcher
{
    private static readonly AsyncLocal<bool> handling = new();

    public Task SendAsync(ICommand command, CancellationToken cancellationToken = default) =>
        SendAsync<NoResponse>(command, cancellationToken);

    // Async on purpose: the AsyncLocal flag then reverts for the caller when the Request is done.
    public async Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (handling.Value) throw new InvalidOperationException($"{RequestNames.Of(request.GetType())} was sent while another Request was being handled. Handlers and Validators do not send Requests: put shared logic in a Query or a service instead.");

        handling.Value = true;
        await using var scope = await EnterScopeAsync();
        var runner = (RequestRunner<TResponse>)RequestRunners.For(request.GetType());
        return await runner.SendAsync(request, scope.Services, cancellationToken);
    }

    public async Task<ValidationResult> ValidateAsync(object request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var scope = await EnterScopeAsync();
        return await RequestRunners.For(request.GetType()).ValidateAsync(request, scope.Services, cancellationToken);
    }

    /// <summary>The scope in which one Request runs, with <see cref="ICurrentUser"/> set.</summary>
    protected abstract ValueTask<RequestScope> EnterScopeAsync();
}

/// <summary>The services of one Request; disposing it ends the scope if the Dispatcher created it.</summary>
internal readonly record struct RequestScope(IServiceProvider Services, IAsyncDisposable? OwnScope) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => OwnScope?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// Blazor Server: the circuit's scope lives as long as the connection, so every Request gets a fresh scope.
/// AuthenticationStateProvider only exists in the circuit's scope, so the user is copied across.
/// </summary>
internal sealed class CircuitDispatcher(IServiceScopeFactory scopeFactory, AuthenticationStateProvider authenticationStateProvider) : RequestDispatcher
{
    protected override async ValueTask<RequestScope> EnterScopeAsync()
    {
        var authenticationState = await authenticationStateProvider.GetAuthenticationStateAsync();
        var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().Principal = authenticationState.User;
        return new RequestScope(scope.ServiceProvider, scope);
    }
}

/// <summary>
/// A Web API (<see cref="DispatcherOptions.UseRequestScope"/>): every Request runs in the scope of the HTTP request
/// that resolved this Dispatcher, as the user of that request. Without an HTTP request the user is anonymous.
/// </summary>
internal sealed class HttpRequestDispatcher(IServiceProvider services, IHttpContextAccessor httpContextAccessor, CurrentUser currentUser) : RequestDispatcher
{
    protected override ValueTask<RequestScope> EnterScopeAsync()
    {
        currentUser.Principal = httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());
        return ValueTask.FromResult(new RequestScope(services, OwnScope: null));
    }
}
