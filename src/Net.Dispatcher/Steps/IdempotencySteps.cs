using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Steps;

/// <summary>Registered by WithIdempotency.</summary>
internal sealed class IdempotencyEnabled;

/// <summary>What the two steps of one Command share, and the key that an endpoint found in the header of its request.</summary>
internal sealed class IdempotencyContext
{
    public string? HeaderKey { get; set; }

    /// <summary>The Command that runs, when it has a key; its Response is not known yet.</summary>
    public HandledCommand? Running { get; set; }
}

/// <summary>
/// Returns the stored Response of a Command that was handled before with the same key. It comes after the authorization, so
/// nobody gets a Response they may not see, and before the validation, which would refuse a title that exists by now.
/// </summary>
internal sealed class RepeatedCommandStep<TRequest, TResponse>(
    IServiceProvider services,
    IServiceScopeFactory scopes,
    IdempotencyContext context,
    ICurrentUser user,
    IdempotencyOptions options,
    TimeProvider time,
    ILogger<IDispatcher> logger) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };
    private static readonly string requestName = RequestNames.Of(typeof(TRequest));

    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        if (!isCommand || KeyOf(request) is not { } key) return await next();
        if (user is { IsAuthenticated: true, Id: null }) throw new InvalidOperationException($"{requestName} has an idempotency key, which belongs to its user, but the user who signed in has no claim {ClaimTypes.NameIdentifier}, so users cannot be told apart. Map the claim with their id to that one.");

        var id = Hash($"{typeof(TRequest).FullName}\n{user.Id}\n{key}");
        var requestHash = Hash(JsonSerializer.Serialize(request));
        if (await FindAsync(id, cancellationToken) is { } handled) return ResponseOf(handled, requestHash);

        context.Running = new HandledCommand(id, requestHash, Response: null, time.GetUtcNow().UtcDateTime);
        try
        {
            return await next();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The same Command may have committed at the same time: this one then failed on the key, or on what that one
            // changed. A failure of its own goes on.
            if (await FindAfterFailureAsync(id, exception, cancellationToken) is not { } winner) throw;

            return ResponseOf(winner, requestHash);
        }
        finally
        {
            context.Running = null;
        }
    }

    private string? KeyOf(TRequest request)
    {
        var enabled = services.GetService<IdempotencyEnabled>() is not null;
        if (request is not IIdempotentCommand { IdempotencyKey: { } key }) return enabled ? context.HeaderKey : null;
        if (!enabled) throw new InvalidOperationException($"{requestName} has an idempotency key, but the Dispatcher does not use them: call WithIdempotency() on the builder that AddDispatcher returns.");

        return key;
    }

    // A scope of its own: the DbContext or session of this Command may be unusable after a failure.
    private async Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();

        // The database may depend on the user, such as one per tenant.
        scope.ServiceProvider.GetRequiredService<CurrentUser>().Principal = user.Principal;
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        if (await store.FindAsync(id, cancellationToken) is not { } handled) return null;

        var forgetBefore = time.GetUtcNow().UtcDateTime - options.RememberFor;
        if (handled.HandledAt >= forgetBefore) return handled;

        // It expired, but was not cleaned up yet: it would keep this Command from being added.
        await store.ForgetAsync(forgetBefore, cancellationToken);
        return null;
    }

    private async Task<HandledCommand?> FindAfterFailureAsync(string id, Exception exception, CancellationToken cancellationToken)
    {
        try
        {
            return await FindAsync(id, cancellationToken);
        }
        catch (Exception findException) when (!cancellationToken.IsCancellationRequested)
        {
            // Such as a database that is down: the failure of the Command itself says more.
            IdempotencyLog.CannotFind(logger, findException, requestName, exception.GetType().Name);
            return null;
        }
    }

    private TResponse ResponseOf(HandledCommand handled, string requestHash)
    {
        if (handled.RequestHash != requestHash) throw new ConflictException("This idempotency key was used before, for a request with other contents.");

        IdempotencyLog.Repeated(logger, requestName);
        return handled.Response is { } response ? JsonSerializer.Deserialize<TResponse>(response)! : default!;
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>Inside the transaction: stores a Command that has a key with its Response, so both commit together, or neither.</summary>
internal sealed class HandledCommandStep<TRequest, TResponse>(IdempotencyContext context, IServiceProvider services) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        if (context.Running is not { } running) return await next();

        var response = await next();
        var json = typeof(TResponse) == typeof(NoResponse) ? null : JsonSerializer.Serialize(response);
        await services.GetRequiredService<IIdempotencyStore>().AddAsync(running with { Response = json }, cancellationToken);
        return response;
    }
}

/// <summary>The store until a transaction provider brings one.</summary>
internal sealed class NoIdempotencyStore : IIdempotencyStore
{
    public const string Problem =
        "WithIdempotency needs a store, and the Dispatcher has none: choose a transaction provider with one, such as WithEntityFrameworkCore, WithDapper or WithNHibernate, or WithIdempotencyStore for one of your own.";

    public Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task AddAsync(HandledCommand command, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task<int> ForgetAsync(DateTime before, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);
}

/// <summary>Forgets old Commands, every hour while the app runs. Without a store, the app refuses to start.</summary>
internal sealed class IdempotencyCleanupService(IServiceScopeFactory scopes, IdempotencyOptions options, TimeProvider time, ILogger<IdempotencyCleanupService> logger) : BackgroundService
{
    private static readonly TimeSpan interval = TimeSpan.FromHours(1);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            if (scope.ServiceProvider.GetRequiredService<IIdempotencyStore>() is NoIdempotencyStore) throw new InvalidOperationException(NoIdempotencyStore.Problem);
        }

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            do
            {
                await ForgetAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The app stops.
        }
    }

    private async Task ForgetAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().ForgetAsync(time.GetUtcNow().UtcDateTime - options.RememberFor, stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            IdempotencyLog.CleanupFailed(logger, exception);
        }
    }
}

internal static partial class IdempotencyLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "{Request} was sent again with the same idempotency key; its stored Response was returned")]
    public static partial void Repeated(ILogger logger, string request);

    [LoggerMessage(Level = LogLevel.Warning, Message = "After {Request} failed with {Reason}, it could not be checked whether it was handled before")]
    public static partial void CannotFind(ILogger logger, Exception exception, string request, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Old Commands with an idempotency key could not be removed; trying again in an hour")]
    public static partial void CleanupFailed(ILogger logger, Exception exception);
}
