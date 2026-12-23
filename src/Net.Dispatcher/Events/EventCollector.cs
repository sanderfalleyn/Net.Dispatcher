using System.Diagnostics;
using System.Text.Json;

namespace Net.Dispatcher.Events;

/// <summary>
/// <see cref="IEvents"/>: collects the events of one attempt of a Command or an event handler, and adds them to the
/// outbox in its transaction. A retry of the attempt starts with none.
/// </summary>
internal sealed class EventCollector(
    EventRegistry registry,
    EventOptions options,
    IOutbox outbox,
    ICurrentUser user,
    TimeProvider time,
    IEnumerable<IEventPublisher> publishers) : IEvents
{
    // With the span it was raised in, so the span of its delivery joins that trace; and when it is due, if it has a delay.
    private readonly List<(IEvent Event, string? TraceParent, DateTime? DueAt)> raised = [];
    private int? depth;

    public void Raise(IEvent @event) => Raise(@event, dueAt: null);

    public void Raise(IEvent @event, TimeSpan after)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(after, TimeSpan.Zero);
        var now = time.GetUtcNow().UtcDateTime;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(after, DateTime.MaxValue - now);
        Raise(@event, now + after);
    }

    private void Raise(IEvent @event, DateTime? dueAt)
    {
        ArgumentNullException.ThrowIfNull(@event);

        var name = EventNames.Of(@event.GetType());
        if (!registry.IsEnabled) throw new InvalidOperationException($"{name} was raised, but the Dispatcher has no events: call WithEvents() on the builder that AddDispatcher returns.");
        if (depth is not { } current) throw new InvalidOperationException($"{name} was raised outside a Command: raise events from the Handler of a Command, or from an event handler.");
        if (current > options.MaxDepth) throw new InvalidOperationException($"{name} was raised at depth {current}, deeper than MaxDepth ({options.MaxDepth}) allows: events probably raise each other in a loop.");

        raised.Add((@event, Activity.Current?.Id, dueAt));
    }

    /// <summary>Runs one attempt and adds its events to the outbox; returns whether there were any.</summary>
    public async Task<(TResult Result, bool RaisedEvents)> CollectAsync<TResult>(int eventDepth, Func<Task<TResult>> attempt, CancellationToken cancellationToken)
    {
        raised.Clear();
        depth = eventDepth;
        try
        {
            var result = await attempt();
            var messages = ToMessages(eventDepth);
            if (messages is not [])
            {
                await outbox.AddAsync(messages, cancellationToken);
            }

            return (result, messages is not []);
        }
        finally
        {
            raised.Clear();
            depth = null;
        }
    }

    private List<OutboxMessage> ToMessages(int eventDepth)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var publishes = publishers.Any();
        var messages = new List<OutboxMessage>();
        foreach (var (@event, traceParent, dueAt) in raised)
        {
            var type = @event.GetType();
            var eventId = Guid.CreateVersion7();
            var payload = JsonSerializer.Serialize(@event, type, options.SerializerOptions);

            // With a broker, it brings the event to the handlers; without one, every handler gets a row of its own.
            var handlers = publishes ? [null] : registry.HandlersOf(type).Select(handler => (string?)EventNames.Of(handler));
            foreach (var handler in handlers)
            {
                messages.Add(new OutboxMessage(
                    Guid.CreateVersion7(), eventId, EventNames.Of(type), payload, handler, user.Id, user.Principal.Identity?.Name,
                    eventDepth, now, Attempts: 0, NextAttemptAt: dueAt ?? now, Error: null)
                {
                    TraceParent = traceParent,
                });
            }
        }

        return messages;
    }
}
