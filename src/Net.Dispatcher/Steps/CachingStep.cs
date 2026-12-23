using System.Collections.Concurrent;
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
internal sealed class CachingStep<TRequest, TResponse>(IServiceProvider services, CachedResponses responses, ForgottenTags forgotten, ICurrentUser user)
    : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };
    private static readonly string requestName = RequestNames.Of(typeof(TRequest));

    // A new build has keys of its own: its Response may look different.
    private static readonly string keyPrefix = $"{typeof(TRequest).FullName}:{typeof(TRequest).Module.ModuleVersionId:N}";

    public Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        if (isCommand) return responses.ForgetAfterAsync(requestName, next);
        return request is ICachedRequest cached ? HandleCachedAsync(request, cached, next, cancellationToken) : next();
    }

    private async Task<TResponse> HandleCachedAsync(TRequest request, ICachedRequest cached, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        // Without an id, users cannot be told apart.
        var isPersonal = !cached.IsSameForEveryUser;
        if (cached.CacheFor <= TimeSpan.Zero || (isPersonal && user is { IsAuthenticated: true, Id: null })) return await next();

        var cache = services.GetService<HybridCache>() ?? throw new InvalidOperationException(CachedResponses.NoCache);
        var key = KeyOf(request, isPersonal);
        var tags = cached.CacheTags.ToList();
        var options = new HybridCacheEntryOptions { Expiration = cached.CacheFor };
        while (true)
        {
            var ran = false;
            try
            {
                // Of several that ask for the same at the same time, one runs its Handler and the others wait for it. The
                // cache gets no token to cancel: it would then run the Handler on its own, also after the scope of this
                // Request is gone. The Handler itself has the token.
                var entry = await cache.GetOrCreateAsync(key, async _ =>
                {
                    ran = true;
                    var startedAt = forgotten.Now;
                    return new CachedResponse<TResponse>(await next(), startedAt);
                }, options, tags, CancellationToken.None);

                // A Command changed the data while the Handler was reading it. The cache does not see that: to it, the
                // Response is as new as the moment it was stored.
                var isOld = forgotten.AnySince(tags, entry.StartedAt);
                if (isOld && ran)
                {
                    await cache.RemoveAsync(key, CancellationToken.None);
                }

                if (!isOld || ran)
                {
                    Record(isHit: !ran);
                    return entry.Response;
                }

                // This Request may have begun after the change, so it does not take the old Response: it reads again, and
                // what it stores takes the place of the old one.
                options = new HybridCacheEntryOptions
                {
                    Expiration = cached.CacheFor,
                    Flags = HybridCacheEntryFlags.DisableLocalCacheRead | HybridCacheEntryFlags.DisableDistributedCacheRead,
                };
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

/// <summary>What the cache holds.</summary>
/// <param name="Response">The Response.</param>
/// <param name="StartedAt">When its Handler began to read, in ticks.</param>
internal sealed record CachedResponse<TResponse>(TResponse Response, long StartedAt);

/// <summary>
/// When this app last forgot each tag. It keeps one number per tag that was ever forgotten, as the HybridCache of .NET
/// does itself.
/// </summary>
internal sealed class ForgottenTags(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, long> forgottenAt = new(StringComparer.Ordinal);

    public long Now => time.GetUtcNow().UtcTicks;

    public void Add(IEnumerable<string> tags)
    {
        var now = Now;
        foreach (var tag in tags)
        {
            forgottenAt[tag] = now;
        }
    }

    public bool AnySince(IEnumerable<string> tags, long startedAt) =>
        tags.Any(tag => forgottenAt.TryGetValue(tag, out var at) && at >= startedAt);
}

/// <summary>Collects the tags that a Handler forgets, until the transaction around it is over.</summary>
internal sealed class CachedResponses(IServiceProvider services, ForgottenTags forgottenTags, ILogger<IDispatcher> logger) : ICachedResponses
{
    public const string NoCache =
        "The Dispatcher needs a HybridCache for the Requests that implement ICachedRequest, and the app has none: call services.AddHybridCache(), of the package Microsoft.Extensions.Caching.Hybrid.";

    private HashSet<string>? forgotten;

    public void Forget(params IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (forgotten is null) throw new InvalidOperationException("Forget was called outside a Command: call it from the Handler of a Command, or from an event handler.");
        if (services.GetService<HybridCache>() is null) throw new InvalidOperationException(NoCache);

        forgotten.UnionWith(tags);
    }

    /// <summary>Runs <paramref name="transaction"/>, and then forgets the tags that its Handler named.</summary>
    public async Task<TResult> ForgetAfterAsync<TResult>(string name, Func<Task<TResult>> transaction)
    {
        forgotten = new(StringComparer.Ordinal);
        try
        {
            return await transaction();
        }
        finally
        {
            // After a failure too: the commit may have gone through, and forgetting too much does no harm.
            var tags = forgotten.ToList();
            forgotten = null;
            await ForgetNowAsync(name, tags);
        }
    }

    private async Task ForgetNowAsync(string name, List<string> tags)
    {
        if (tags is []) return;

        try
        {
            forgottenTags.Add(tags);
            await services.GetRequiredService<HybridCache>().RemoveByTagAsync(tags, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The Command is done: it must not look as if it failed.
            CachingLog.CannotForget(logger, exception, name);
        }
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
    [LoggerMessage(Level = LogLevel.Error, Message = "{Name} was handled, but the cached Responses it changed could not be forgotten; they stay until they expire")]
    public static partial void CannotForget(ILogger logger, Exception exception, string name);
}
