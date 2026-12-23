namespace Net.Dispatcher.Events;

/// <summary><see cref="ICurrentEvent"/>: the delivery sets it before it creates the event handler.</summary>
internal sealed class CurrentEvent : ICurrentEvent
{
    public OutboxMessage? Message { get; set; }

    public Guid Id => Current.EventId;

    public int Attempt => Current.Attempts;

    private OutboxMessage Current => Message ?? throw new InvalidOperationException("There is no current event: only an event handler has one.");
}
