using System.Text.Json;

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

    /// <summary>
    /// Raises <paramref name="event"/> like <see cref="Raise(IEvent)"/>, and delivers it only after <paramref name="after"/>
    /// has passed, such as a reminder a day later. It waits in the outbox, so it survives a restart, and arrives at most
    /// <see cref="EventOptions.PollingInterval"/> late. It cannot be taken back: let its handler check whether it still matters.
    /// </summary>
    /// <param name="event">What happened.</param>
    /// <param name="after">How long to wait, from now.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="after"/> is negative, or too long for a date.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="Raise(IEvent)"/>.</exception>
    /// <exception cref="NotSupportedException">An implementation of your own, such as a fake in a test, does not have this method.</exception>
    void Raise(IEvent @event, TimeSpan after) => throw new NotSupportedException($"{GetType().Name} does not implement {nameof(IEvents)}.{nameof(Raise)} with a delay.");
}

/// <summary>The event that an <see cref="IEventHandler{TEvent}"/> handles: inject it into the handler.</summary>
public interface ICurrentEvent
{
    /// <summary>
    /// The id of the event: the same for every attempt, for every handler, and in every app that a message broker brings it
    /// to. Pass it on, with the name of the handler, where work outside the database must not happen twice.
    /// </summary>
    /// <exception cref="InvalidOperationException">No event handler runs.</exception>
    Guid Id { get; }

    /// <summary>Which attempt this is: 1 for the first, at most <see cref="EventOptions.MaxAttempts"/>.</summary>
    /// <exception cref="InvalidOperationException">No event handler runs.</exception>
    int Attempt { get; }
}

/// <summary>
/// Reacts to an event, after the Command that raised it committed. WithEvents registers every class in the assembly that
/// implements this interface. Each handler runs on its own, in a transaction of its own: it may change data and raise events
/// itself, and when it fails, the Dispatcher tries it again later without running the other handlers again.
/// </summary>
/// <typeparam name="TEvent">The event it reacts to: exactly this type, not the events that derive from it.</typeparam>
public interface IEventHandler<in TEvent>
    where TEvent : IEvent
{
    /// <summary>Reacts to <paramref name="event"/>.</summary>
    /// <param name="event">What happened.</param>
    /// <param name="cancellationToken">Cancels the handler when the app stops, or when it runs longer than <see cref="EventOptions.LockDuration"/>.</param>
    /// <returns>A task that completes when the handler is done.</returns>
    Task HandleAsync(TEvent @event, CancellationToken cancellationToken);
}

/// <summary>An event as it travels from the app that raised it to its handlers, such as through a message broker.</summary>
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

    /// <summary>
    /// Gives back a row that was claimed and not delivered, because the app stops: takes back the attempt, and makes it due at
    /// <paramref name="nextAttemptAt"/>. Only while the row still has the attempts of <paramref name="message"/>: otherwise
    /// another instance has claimed it. By default this does nothing, and the row is due again once its claim passes.
    /// </summary>
    /// <param name="message">The row, as <see cref="ClaimAsync"/> returned it.</param>
    /// <param name="nextAttemptAt">When it is due, in UTC.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when it is given back.</returns>
    Task ReleaseAsync(OutboxMessage message, DateTime nextAttemptAt, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Whether <see cref="ReceiveAsync"/> also recognizes an event whose handler has run already, which takes a table of
    /// its own, the inbox. Default false.
    /// </summary>
    bool RemembersReceived => false;

    /// <summary>
    /// Whether <paramref name="handler"/> received this event before: for the names a handler had earlier, which
    /// <see cref="ReceiveAsync"/> does not know. By default only while its row waits: see <see cref="ContainsAsync"/>.
    /// </summary>
    /// <param name="eventId">The id of the event.</param>
    /// <param name="handler">The name of the handler.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>True when it did.</returns>
    Task<bool> HasReceivedAsync(Guid eventId, string handler, CancellationToken cancellationToken) => ContainsAsync(eventId, handler, cancellationToken);

    /// <summary>
    /// Adds the row of an event that a message broker brought, in the transaction that runs, unless its handler received the
    /// event before. By default it recognizes an event only while its row waits: see <see cref="ContainsAsync"/>.
    /// </summary>
    /// <param name="message">The row; its <see cref="OutboxMessage.Handler"/> is not null.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>False when the handler received the event before, and nothing was added.</returns>
    async Task<bool> ReceiveAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (await ContainsAsync(message.EventId, message.Handler!, cancellationToken)) return false;

        await AddAsync([message], cancellationToken);
        return true;
    }

    /// <summary>Forgets which events were received before <paramref name="before"/>: a duplicate of them would run its handler again.</summary>
    /// <param name="before">The time, in UTC.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many were forgotten; 0 for an outbox that does not remember them.</returns>
    Task<int> ForgetReceivedAsync(DateTime before, CancellationToken cancellationToken) => Task.FromResult(0);

    /// <summary>
    /// Counts the rows, for the health check of AddDispatcherOutbox. An outbox of your own needs it only for that check:
    /// without it, this throws.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many rows wait, and how many the Dispatcher gave up on.</returns>
    /// <exception cref="NotSupportedException">This outbox does not implement it.</exception>
    Task<OutboxStatus> GetStatusAsync(CancellationToken cancellationToken) => throw NotImplementedBy(this, nameof(GetStatusAsync));

    /// <summary>
    /// The rows on which the Dispatcher gave up, whose <see cref="OutboxMessage.NextAttemptAt"/> is null, oldest first,
    /// for <see cref="IGivenUpEvents"/>. An outbox of your own needs it only for that: without it, this throws.
    /// </summary>
    /// <param name="count">The most rows to return.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The rows.</returns>
    /// <exception cref="NotSupportedException">This outbox does not implement it.</exception>
    Task<IReadOnlyList<OutboxMessage>> GetGivenUpAsync(int count, CancellationToken cancellationToken) => throw NotImplementedBy(this, nameof(GetGivenUpAsync));

    /// <summary>
    /// Lets rows on which the Dispatcher gave up be delivered again: sets their attempts back to 0, and their next attempt
    /// to <paramref name="nextAttemptAt"/>. Any other row is left alone. For <see cref="IGivenUpEvents"/>; an outbox of your
    /// own needs it only for that: without it, this throws.
    /// </summary>
    /// <param name="id">The id of the row, or null for every row on which the Dispatcher gave up.</param>
    /// <param name="nextAttemptAt">When to deliver them, in UTC.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many rows will be delivered again.</returns>
    /// <exception cref="NotSupportedException">This outbox does not implement it.</exception>
    Task<int> RetryGivenUpAsync(Guid? id, DateTime nextAttemptAt, CancellationToken cancellationToken) => throw NotImplementedBy(this, nameof(RetryGivenUpAsync));

    /// <summary>
    /// Removes a row on which the Dispatcher gave up; any other row is left alone. For <see cref="IGivenUpEvents"/>; an
    /// outbox of your own needs it only for that: without it, this throws.
    /// </summary>
    /// <param name="id">The id of the row.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>True when it removed the row.</returns>
    /// <exception cref="NotSupportedException">This outbox does not implement it.</exception>
    Task<bool> RemoveGivenUpAsync(Guid id, CancellationToken cancellationToken) => throw NotImplementedBy(this, nameof(RemoveGivenUpAsync));

    private static NotSupportedException NotImplementedBy(IOutbox outbox, string member) =>
        new($"{outbox.GetType().Name} does not implement {nameof(IOutbox)}.{member}.");
}

/// <summary>How many rows the outbox holds, and since when they are due.</summary>
/// <param name="Waiting">How many rows wait for a delivery, those that run right now, are tried again later or were raised with a delay included.</param>
/// <param name="NextAttemptAt">When the first of them is due, in UTC: in the past when it is late; null when none waits.</param>
/// <param name="GivenUp">On how many rows the Dispatcher gave up.</param>
public sealed record OutboxStatus(int Waiting, DateTime? NextAttemptAt, int GivenUp);

/// <summary>
/// The events on which the Dispatcher gave up after <see cref="EventOptions.MaxAttempts"/>: inject it to show them to an
/// administrator, and to deliver them again or remove them. Every call works on its own, outside the transaction of a
/// Command. An <see cref="OutboxMessage"/> holds the contents of its event and its user: authorize who sees it.
/// </summary>
public interface IGivenUpEvents
{
    /// <summary>The deliveries that were given up, oldest first, each with its <see cref="OutboxMessage.Error"/>.</summary>
    /// <param name="count">The most deliveries to return.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One row per event and handler; <see cref="OutboxMessage.Handler"/> is null when publishing the event failed.</returns>
    Task<IReadOnlyList<OutboxMessage>> ListAsync(int count = 100, CancellationToken cancellationToken = default);

    /// <summary>Delivers an event again to the handler that failed, right away and with <see cref="EventOptions.MaxAttempts"/> new attempts.</summary>
    /// <param name="id">The <see cref="OutboxMessage.Id"/> of the row, not the id of the event.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>False when the Dispatcher did not give up on it, or no longer has it.</returns>
    Task<bool> RetryAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Delivers every event again on which the Dispatcher gave up, such as after a mail server was down.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many deliveries are tried again.</returns>
    Task<int> RetryAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes a delivery that need not happen anymore. The event is gone for that handler: it cannot be undone.</summary>
    /// <param name="id">The <see cref="OutboxMessage.Id"/> of the row, not the id of the event.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>False when the Dispatcher did not give up on it, or no longer has it.</returns>
    Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken = default);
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

    /// <summary>
    /// Stores <paramref name="envelope"/> for <paramref name="handler"/>, unless the handler received it before: a broker may
    /// bring an event twice. See <see cref="EventOptions.RememberReceivedFor"/>.
    /// </summary>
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

    /// <summary>
    /// How long a claimed row stays claimed, so another instance does not deliver it at the same time; default 5 minutes. It
    /// is also the longest that an event handler may run: after that its token is cancelled, and it is tried again later.
    /// </summary>
    public TimeSpan LockDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long to wait after the given failed attempt, 1 for the first; default 2, 4, 8 ... seconds, at most an hour.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } = attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 3600));

    /// <summary>How deep events may raise each other through their handlers, as a guard against a loop; default 10.</summary>
    public int MaxDepth { get; set; } = 10;

    /// <summary>
    /// How long to remember which events a message broker brought, so one that it brings again does not run its handler
    /// again; default 7 days. It takes the inbox, a table that you add next to the outbox: without it, an event is only
    /// recognized while it waits in the outbox.
    /// </summary>
    public TimeSpan RememberReceivedFor { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How events are written as JSON, and read back; default the defaults of System.Text.Json. The rows that wait in the
    /// outbox, and the other apps on a message broker, must understand it too.
    /// </summary>
    public JsonSerializerOptions SerializerOptions { get; set; } = JsonSerializerOptions.Default;

    internal void CopyFrom(EventOptions other)
    {
        PollingInterval = other.PollingInterval;
        BatchSize = other.BatchSize;
        MaxAttempts = other.MaxAttempts;
        LockDuration = other.LockDuration;
        RetryDelay = other.RetryDelay;
        MaxDepth = other.MaxDepth;
        RememberReceivedFor = other.RememberReceivedFor;
        SerializerOptions = other.SerializerOptions;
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
