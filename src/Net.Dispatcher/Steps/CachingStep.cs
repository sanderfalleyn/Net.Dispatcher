using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Steps;

/// <summary>
/// Around the transaction: gives the cached Response of an <see cref="ICachedRequest"/>, without a connection to the
/// database, and forgets what a Command changed after its commit. Before the commit, another Request could still read the
/// old data and cache it again.
/// </summary>
internal sealed class CachingStep<TRequest, TResponse>(IServiceProvider services, CachedResponses responses, ICurrentUser user, ILogger<IDispatcher> logger)
    : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };
    private static readonly string requestName = RequestNames.Of(typeof(TRequest));

    // A new build has keys of its own: its Response may look different.
    private static readonly string keyPrefix = $"{typeof(TRequest).FullName}:{typeof(TRequest).Module.ModuleVersionId:N}";

    public Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        if (isCommand) return HandleCommandAsync(next);
        return request is ICachedRequest cached ? HandleCachedAsync(request, cached, next, cancellationToken) : next();
    }

    private async Task<TResponse> HandleCommandAsync(Func<Task<TResponse>> next)
    {
        responses.Open();
        try
        {
            return await next();
        }
        finally
        {
            // After a failure too: the commit may have gone through, and forgetting too much does no harm.
            await ForgetAsync(responses.Close());
        }
    }

    private async Task ForgetAsync(IReadOnlyList<string> tags)
    {
        if (tags is []) return;

        try
        {
            await services.GetRequiredService<HybridCache>().RemoveByTagAsync(tags, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The Command is done: it must not look as if it failed.
            CachingLog.CannotForget(logger, exception, requestName);
        }
    }

    private async Task<TResponse> HandleCachedAsync(TRequest request, ICachedRequest cached, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        // Without an id, users cannot be told apart.
        var isPersonal = !cached.IsSameForEveryUser;
        if (cached.CacheFor <= TimeSpan.Zero || (isPersonal && user is { IsAuthenticated: true, Id: null })) return await next();

        var cache = services.GetService<HybridCache>() ?? throw new InvalidOperationException(CachedResponses.NoCache);
        var key = KeyOf(request, isPersonal);
        var options = new HybridCacheEntryOptions { Expiration = cached.CacheFor };
        while (true)
        {
            var ran = false;
            try
            {
                // Of several that ask for the same at the same time, one runs its Handler and the others wait for it. The
                // cache gets no token to cancel: it would then run the Handler on its own, also after the scope of this
                // Request is gone. The Handler itself has the token.
                var response = await cache.GetOrCreateAsync(key, async _ =>
                {
                    ran = true;
                    return await next();
                }, options, cached.CacheTags, CancellationToken.None);
                Record(isHit: !ran);
                return response;
            }
            catch (OperationCanceledException) when (!ran && !cancellationToken.IsCancellationRequested)
            {
                // The one that ran was cancelled, and this one was not: it tries again.
            }
        }
    }

    // The culture is part of it: a Response may hold translated or formatted text.
    private string KeyOf(TRequest request, bool isPersonal)
    {
        var owner = isPersonal ? JsonSerializer.Serialize(user.Id) : "everyone";
        var contents = $"{owner}\n{CultureInfo.CurrentCulture.Name}\n{CultureInfo.CurrentUICulture.Name}\n{JsonSerializer.Serialize(request)}";
        return $"{keyPrefix}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(contents)))}";
    }

    // Only on the span of this Request: without a listener, the current one belongs to someone else.
    private static void Record(bool isHit)
    {
        if (Activity.Current is { } activity && activity.Source == Telemetry.Source)
        {
            activity.SetTag(Telemetry.Cached, isHit);
        }
    }
}

/// <summary>Collects the tags that the Handler of a Command forgets, until its transaction is over.</summary>
internal sealed class CachedResponses(IServiceProvider services) : ICachedResponses
{
    public const string NoCache =
        "The Dispatcher needs a HybridCache for the Requests that implement ICachedRequest, and the app has none: call services.AddHybridCache(), of the package Microsoft.Extensions.Caching.Hybrid.";

    private HashSet<string>? forgotten;

    public void Forget(params IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (forgotten is null) throw new InvalidOperationException("Forget was called outside a Command. In an event handler, call RemoveByTagAsync of the HybridCache instead.");
        if (services.GetService<HybridCache>() is null) throw new InvalidOperationException(NoCache);

        forgotten.UnionWith(tags);
    }

    public void Open() => forgotten = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Close()
    {
        IReadOnlyList<string> tags = [.. forgotten ?? []];
        forgotten = null;
        return tags;
    }
}

/// <summary>Registered when the app has an <see cref="ICachedRequest"/>: without a cache, the app refuses to start.</summary>
internal sealed class CacheCheck(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        services.GetService<HybridCache>() is null ? throw new InvalidOperationException(CachedResponses.NoCache) : Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static partial class CachingLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "{Request} was handled, but the cached Responses it changed could not be forgotten; they stay until they expire")]
    public static partial void CannotForget(ILogger logger, Exception exception, string request);
}
