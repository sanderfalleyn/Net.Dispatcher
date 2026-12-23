namespace Net.Dispatcher;

/// <summary>Something that happened in a Command, such as "TodoCompleted": a Handler raises it through <see cref="IEvents"/>.</summary>
public interface IEvent;

/// <summary>
/// Raises events from the Handler of a Command, or from an event handler: inject it. The Dispatcher stores them in the
/// outbox in the same transaction as the Command, and delivers them to every <see cref="IEventHandler{TEvent}"/> after
/// the commit. When the Command fails, its events are never stored. Call WithEvents on the builder of AddDispatcher first.
/// </summary>
public interface IEvents
{
    /// <summary>Raises <paramref name="event"/>; it is stored when the Command commits.</summary>
    /// <param name="event">What happened.</param>
    /// <exception cref="InvalidOperationException">
    /// WithEvents was not called, the Request only reads, or events raise each other deeper than <see cref="EventOptions.MaxDepth"/>.
    /// </exception>
    void Raise(IEvent @event);
}

/// <summary>
/// Reacts to an event, after the Command that raised it committed. WithEvents registers every class in the assembly that
/// implements this interface. Each handler runs on its own, in a transaction of its own: it may change data and raise events
/// itself, and when it fails, the Dispatcher tries it again later without running the other handlers again.
/// </summary>
/// <typeparam name="TEvent">The event it reacts to.</typeparam>
public interface IEventHandler<in TEvent>
    where TEvent : IEvent
{
    /// <summary>Reacts to <paramref name="event"/>.</summary>
    /// <param name="event">What happened.</param>
    /// <param name="cancellationToken">Cancels the handler when the app stops.</param>
    /// <returns>A task that completes when the handler is done.</returns>
    Task HandleAsync(TEvent @event, CancellationToken cancellationToken);
}

/// <summary>An event as it travels from the app that raised it to its handlers, such as through RabbitMQ.</summary>
/// <param name="EventId">The id of the event, the same for every handler and every delivery.</param>
/// <param name="EventType">The name of the event: see <see cref="EventNames.Of"/>.</param>
/// <param name="Payload">The event as JSON.</param>
/// <param name="UserId">The id of the user whose Command raised it, or null for an anonymous user.</param>
/// <param name="UserName">The name of that user, or null.</param>
/// <param name="Depth">1 for an event of a Command; one more for every event handler in between.</param>
public sealed record EventEnvelope(Guid EventId, string EventType, string Payload, string? UserId, string? UserName, int Depth)
{
    /// <summary>
    /// The W3C traceparent of the span that published or received the event, such as "00-4bf9...-00f0...-01", so the
    /// trace of the Command goes on in its handlers; null when there was none.
    /// </summary>
    public string? TraceParent { get; init; }
}

/// <summary>
/// One row of the outbox: an event for one handler, or for the publisher when <paramref name="Handler"/> is null.
/// The outbox of EF Core, Dapper or NHibernate stores it; a provider of your own implements <see cref="IOutbox"/>.
/// </summary>
/// <param name="Id">The id of this row.</param>
/// <param name="EventId">The id of the event.</param>
/// <param name="EventType">The name of the event: see <see cref="EventNames.Of"/>.</param>
/// <param name="Payload">The event as JSON.</param>
/// <param name="Handler">The name of the handler, or null when the event goes to the <see cref="IEventPublisher"/>.</param>
/// <param name="UserId">The id of the user whose Command raised it.</param>
/// <param name="UserName">The name of that user.</param>
/// <param name="Depth">1 for an event of a Command; one more for every event handler in between.</param>
/// <param name="CreatedAt">When it was stored, in UTC.</param>
/// <param name="Attempts">How often its delivery began.</param>
/// <param name="NextAttemptAt">When to deliver it next, in UTC; null once the Dispatcher gave up on it.</param>
/// <param name="Error">Why the last delivery failed.</param>
public sealed record OutboxMessage(
    Guid Id,
    Guid EventId,
    string EventType,
    string Payload,
    string? Handler,
    string? UserId,
    string? UserName,
    int Depth,
    DateTime CreatedAt,
    int Attempts,
    DateTime? NextAttemptAt,
    string? Error)
{
    /// <summary>
    /// The W3C traceparent of the span in which the event was raised or received, so the span of its delivery joins
    /// that trace; null when there was none. The outbox stores it in its column TraceParent.
    /// </summary>
    public string? TraceParent { get; init; }
}

/// <summary>
/// The table of events that wait for delivery. Every transaction provider of the Net.Dispatcher packages has one, which
/// works in the transaction of its Commands. For a provider of your own, choose yours with <see cref="DispatcherBuilder.WithOutbox{TOutbox}"/>.
/// </summary>
public interface IOutbox
{
    /// <summary>Adds <paramref name="messages"/> in the transaction of the Command that runs, so they are saved with it.</summary>
    /// <param name="messages">The rows to add.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when they are added.</returns>
    Task AddAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken);

    /// <summary>Whether a row of this event for this handler is stored, to skip an event that arrives twice.</summary>
    /// <param name="eventId">The id of the event.</param>
    /// <param name="handler">The name of the handler.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>True when it is stored.</returns>
    Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken);

    /// <summary>
    /// Claims at most <paramref name="count"/> rows whose next attempt is due: counts the attempt and moves
    /// <see cref="OutboxMessage.NextAttemptAt"/> to <paramref name="lockedUntil"/>, so another instance of the app does not
    /// claim them too. A row that another instance claimed first is left out.
    /// </summary>
    /// <param name="count">The most rows to claim.</param>
    /// <param name="now">The time, in UTC.</param>
    /// <param name="lockedUntil">Until when the rows are claimed, in UTC.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The claimed rows, with their attempt counted.</returns>
    Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int count, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a delivered row: in the transaction of the event handler when one runs. When another instance of the app
    /// delivered it first, nothing is removed, and the handler's transaction is rolled back.
    /// </summary>
    /// <param name="id">The id of the row.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>True when it removed the row.</returns>
    Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Records why a delivery failed, and when to try again.</summary>
    /// <param name="id">The id of the row.</param>
    /// <param name="error">Why it failed.</param>
    /// <param name="nextAttemptAt">When to try again, in UTC; null to give up.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when it is recorded.</returns>
    Task FailAsync(Guid id, string error, DateTime? nextAttemptAt, CancellationToken cancellationToken);
}

/// <summary>
/// Sends events to a message broker instead of to the app's own handlers, such as WithRabbitMq does. With one, the outbox
/// holds one row per event, and the broker brings it to the handlers. Choose it with <see cref="DispatcherBuilder.WithEventPublisher{TPublisher}"/>.
/// </summary>
public interface IEventPublisher
{
    /// <summary>Publishes <paramref name="envelope"/>; returns once the broker has it.</summary>
    /// <param name="envelope">The event.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the broker has it.</returns>
    Task PublishAsync(EventEnvelope envelope, CancellationToken cancellationToken);
}

/// <summary>
/// Takes in an event that a message broker brings for one of the app's handlers: stores it in the outbox, from where the
/// Dispatcher delivers it to that handler. WithEvents registers it; a package such as Net.Dispatcher.RabbitMQ uses it.
/// </summary>
public interface IEventReceiver
{
    /// <summary>The app's event handlers, each with the names of the events it handles: the broker brings those events to it.</summary>
    IReadOnlyList<EventSubscription> Subscriptions { get; }

    /// <summary>Stores <paramref name="envelope"/> for <paramref name="handler"/>, unless it is stored already.</summary>
    /// <param name="envelope">The event.</param>
    /// <param name="handler">The name of the handler: see <see cref="EventNames.Of"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when it is stored.</returns>
    Task ReceiveAsync(EventEnvelope envelope, string handler, CancellationToken cancellationToken);
}

/// <summary>How the Dispatcher delivers events: set them in WithEvents.</summary>
public sealed class EventOptions
{
    /// <summary>How often the outbox is checked for events that are due. An event of a Command in this app is delivered right after its commit; default 5 seconds.</summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The most rows claimed at a time; default 20.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>How often a delivery is tried before the Dispatcher gives up on it; default 10.</summary>
    public int MaxAttempts { get; set; } = 10;

    /// <summary>How long a claimed row stays claimed, so another instance does not deliver it at the same time; default 5 minutes.</summary>
    public TimeSpan LockDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long to wait after the given failed attempt, 1 for the first; default 2, 4, 8 ... seconds, at most an hour.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } = attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 3600));

    /// <summary>How deep events may raise each other through their handlers, as a guard against a loop; default 10.</summary>
    public int MaxDepth { get; set; } = 10;

    internal void CopyFrom(EventOptions other)
    {
        PollingInterval = other.PollingInterval;
        BatchSize = other.BatchSize;
        MaxAttempts = other.MaxAttempts;
        LockDuration = other.LockDuration;
        RetryDelay = other.RetryDelay;
        MaxDepth = other.MaxDepth;
    }
}

/// <summary>An event handler of the app, with the events it handles.</summary>
/// <param name="Handler">The name of the handler: see <see cref="EventNames.Of"/>.</param>
/// <param name="Events">The names of the events it handles, their aliases included: a broker brings it the events published under any of them.</param>
public sealed record EventSubscription(string Handler, IReadOnlyList<string> Events)
{
    /// <summary>The names the handler had before, from <see cref="EventHandlerNameAttribute.Aliases"/>.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];
}
