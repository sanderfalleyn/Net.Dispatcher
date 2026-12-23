namespace Net.Dispatcher.Testing;

/// <summary>An event that a Handler raised on <see cref="FakeEvents"/>.</summary>
/// <param name="Event">The event.</param>
/// <param name="After">How long its delivery would wait; zero for one raised without a delay.</param>
public sealed record RaisedEvent(IEvent Event, TimeSpan After);

/// <summary>An <see cref="IEvents"/> for the test of a Handler: it keeps what was raised, and delivers nothing.</summary>
public sealed class FakeEvents : IEvents
{
    private readonly List<RaisedEvent> raised = [];

    /// <summary>Every event that was raised, in order, with its delay.</summary>
    public IReadOnlyList<RaisedEvent> Raised => raised;

    /// <summary>Every <typeparamref name="TEvent"/> that was raised, in order.</summary>
    /// <typeparam name="TEvent">The type of the event.</typeparam>
    /// <returns>The events.</returns>
    public IReadOnlyList<TEvent> RaisedOf<TEvent>()
        where TEvent : IEvent =>
        [.. raised.Select(one => one.Event).OfType<TEvent>()];

    /// <inheritdoc />
    public void Raise(IEvent @event) => Raise(@event, TimeSpan.Zero);

    /// <inheritdoc />
    public void Raise(IEvent @event, TimeSpan after)
    {
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentOutOfRangeException.ThrowIfLessThan(after, TimeSpan.Zero);

        raised.Add(new RaisedEvent(@event, after));
    }
}
