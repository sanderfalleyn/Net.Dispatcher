namespace Net.Dispatcher;

/// <summary>
/// A Request that only reads, whose Response the Dispatcher keeps in the app's <c>HybridCache</c>: while it is there, the
/// same Request gets it without a Handler or a database. Every user gets Responses of their own, and authorization and
/// validation always run. Register the cache with <c>services.AddHybridCache()</c>, of the package
/// Microsoft.Extensions.Caching.Hybrid.
/// </summary>
/// <remarks>
/// The Request is recognized by its JSON, so everything that its Response depends on must be in there; the Response must be
/// readable and writable as JSON.
/// </remarks>
/// <example>
/// <code>
/// public sealed record Request(int ListId) : IRequest&lt;Response&gt;, ICachedRequest
/// {
///     TimeSpan ICachedRequest.CacheFor => TimeSpan.FromMinutes(5);
///     IEnumerable&lt;string&gt; ICachedRequest.CacheTags => ["todos", $"list:{ListId}"];
/// }
/// </code>
/// </example>
public interface ICachedRequest
{
    /// <summary>How long the Response is kept; zero to run the Handler this time.</summary>
    TimeSpan CacheFor { get; }

    /// <summary>
    /// What the Response is about, such as "todos" or "todo:5": a Command that changes it calls
    /// <see cref="ICachedResponses.Forget"/> with that tag. None by default.
    /// </summary>
    IEnumerable<string> CacheTags => [];

    /// <summary>
    /// Whether every user gets the same Response, so they share it; false by default. Only for a Handler that does not look
    /// at the user in any way, not even through a filter of the DbContext.
    /// </summary>
    bool IsSameForEveryUser => false;
}

/// <summary>The cached Responses of every <see cref="ICachedRequest"/>. The Handler of a Command injects it.</summary>
public interface ICachedResponses
{
    /// <summary>
    /// Forgets every Response with one of <paramref name="tags"/>, for all users, once the Command that calls this has
    /// committed. Outside a Command, such as in an event handler, call <c>RemoveByTagAsync</c> of the <c>HybridCache</c>.
    /// </summary>
    /// <param name="tags">The tags, as in <see cref="ICachedRequest.CacheTags"/>.</param>
    /// <exception cref="InvalidOperationException">It was called outside a Command, or the app has no <c>HybridCache</c>.</exception>
    void Forget(params IEnumerable<string> tags);
}
