namespace Net.Dispatcher.Testing;

/// <summary>An <see cref="ICachedResponses"/> for the test of a Handler: it keeps the tags that were forgotten.</summary>
public sealed class FakeCachedResponses : ICachedResponses
{
    private readonly List<string> forgotten = [];

    /// <summary>Every tag that was forgotten, in order.</summary>
    public IReadOnlyList<string> Forgotten => forgotten;

    /// <inheritdoc />
    public void Forget(params IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        forgotten.AddRange(tags);
    }
}
