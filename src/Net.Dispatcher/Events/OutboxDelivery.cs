using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Net.Dispatcher.Steps;

namespace Net.Dispatcher.Events;

/// <summary>
/// Delivers the rows of the outbox that are due: a row for a handler runs that handler in a scope and a transaction of its
/// own, a row for the publisher goes to the broker. A failed delivery is tried again later, until MaxAttempts. A row is
/// claimed for LockDuration: a delivery that takes longer is cancelled, since another instance may begin it by then.
/// </summary>
internal sealed class OutboxDelivery(
    IServiceScopeFactory scopes,
    EventRegistry registry,
    EventOptions options,
    TimeProvider time,
    OutboxSignal signal,
    DispatcherMetrics metrics,
    ILogger<OutboxDelivery> logger)
{
    private const int MaxErrorLength = 2000;

    // Of the LockDuration that a delivery must still have when it begins, unless it is the first of its batch.
    private const double MinPartLeft = 0.9;
    private static readonly TimeSpan maxTimer = TimeSpan.FromMilliseconds(int.MaxValue);
    private static readonly TimeSpan timeToGiveBack = TimeSpan.FromSeconds(5);

    /// <summary>Claims a batch of due rows and delivers them; returns how many it claimed.</summary>
    public async Task<int> DeliverDueAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var lockedUntil = now + options.LockDuration;
        IReadOnlyList<OutboxMessage> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<IOutbox>().ClaimAsync(options.BatchSize, now, lockedUntil, cancellationToken);
        }

        var done = 0;
        try
        {
            foreach (var message in due)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var left = lockedUntil - time.GetUtcNow().UtcDateTime;
                if (left <= TimeSpan.Zero || (done > 0 && left < options.LockDuration * MinPartLeft))
                {
                    // Those before it were slow: the rest is claimed again right away, so each gets its whole time.
                    await GiveBackAsync(due.Skip(done));
                    signal.Notify();
                    break;
                }

                await DeliverAsync(message, left, cancellationToken);
                done++;
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The app stops: another instance, or this one after its restart, need not wait until the claim passes.
            await GiveBackAsync(due.Skip(done));
            throw;
        }

        return due.Count;
    }

    private async Task DeliverAsync(OutboxMessage message, TimeSpan left, CancellationToken cancellationToken)
    {
        using var claim = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        claim.CancelAfter(left < maxTimer ? left : maxTimer);
        var destination = message.Handler ?? Telemetry.Publisher;
        var waited = time.GetUtcNow().UtcDateTime - message.CreatedAt;
        metrics.DeliveryDelay.Record(Math.Max(waited.TotalSeconds, 0), new TagList { { Telemetry.EventName, message.EventType }, { Telemetry.EventDestination, destination } });

        // The span joins the trace in which the event was raised, also on a later attempt.
        using var activity = StartActivity(message);
        var started = Stopwatch.GetTimestamp();
        var logDestination = message.Handler ?? "the publisher";
        try
        {
            // A failure is recorded, and gives up in time: this one ended every time without a trace.
            if (message.Attempts > options.MaxAttempts) throw new InvalidOperationException($"Its delivery began {options.MaxAttempts} times and never came to an end, as when the handler brings the app down.{(message.Error is { } last ? $" The last failure that was recorded: {last}" : "")}");

            if (message.Handler is { } handler)
            {
                await RunHandlerAsync(message, handler, claim.Token);
            }
            else
            {
                await PublishAsync(message, activity, claim.Token);
            }

            var elapsed = Stopwatch.GetElapsedTime(started);
            EventLog.Delivered(logger, message.EventType, logDestination, elapsed.TotalMilliseconds);
            Record(activity, message, destination, elapsed, "success", errorType: null);
        }
        catch (DeliveredElsewhereException)
        {
            EventLog.DeliveredElsewhere(logger, message.EventType, logDestination);
            Record(activity, message, destination, Stopwatch.GetElapsedTime(started), "delivered_elsewhere", errorType: null);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
        {
            var exception = claim.IsCancellationRequested
                ? new TimeoutException($"The delivery took longer than the LockDuration of {options.LockDuration}, and was cancelled. Raise EventOptions.LockDuration, or split the work.", failure)
                : failure;
            var elapsed = Stopwatch.GetElapsedTime(started);
            DateTime? nextAttemptAt = message.Attempts >= options.MaxAttempts ? null : time.GetUtcNow().UtcDateTime + options.RetryDelay(message.Attempts);
            if (nextAttemptAt is { } retryAt)
            {
                EventLog.Failed(logger, exception, message.EventType, logDestination, message.Attempts, retryAt);
            }
            else
            {
                EventLog.GaveUp(logger, exception, message.EventType, logDestination, message.Attempts);
            }

            Telemetry.Fail(activity, exception);
            Record(activity, message, destination, elapsed, nextAttemptAt is null ? "gave_up" : "retry", exception.GetType().FullName);

            await RecordFailureAsync(message, exception, nextAttemptAt, cancellationToken);
        }
    }

    // When the database is gone, the other rows of the batch still get their turn; this one is due again once its claim passes.
    private async Task RecordFailureAsync(OutboxMessage message, Exception exception, DateTime? nextAttemptAt, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IOutbox>().FailAsync(message.Id, Describe(exception), nextAttemptAt, cancellationToken);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
        {
            EventLog.CannotRecordFailure(logger, failure, message.EventType, message.Handler ?? "the publisher");
        }
    }

    // Not with the token of the app, which may be stopping.
    private async Task GiveBackAsync(IEnumerable<OutboxMessage> messages)
    {
        using var patience = new CancellationTokenSource(timeToGiveBack);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
            foreach (var message in messages)
            {
                await outbox.ReleaseAsync(message, time.GetUtcNow().UtcDateTime, patience.Token);
            }
        }
        catch (Exception exception)
        {
            EventLog.CannotGiveBack(logger, exception);
        }
    }

    // A handler's span is named like a Request, after its type; a row for the publisher is a "publish".
    private Activity? StartActivity(OutboxMessage message)
    {
        var parent = Telemetry.ParentOf(message.TraceParent);
        Activity? activity;
        if (message.Handler is { } handler)
        {
            var name = registry.FindHandlerType(handler) is { } handlerType ? RequestNames.Of(handlerType) : handler;
            activity = Telemetry.Source.StartActivity(name, ActivityKind.Consumer, parent);
            activity?.SetTag(Telemetry.EventHandler, handler);
        }
        else
        {
            activity = Telemetry.Source.StartActivity($"publish {message.EventType}", ActivityKind.Producer, parent);
        }

        activity?.SetTag(Telemetry.EventName, message.EventType);
        activity?.SetTag(Telemetry.EventId, message.EventId.ToString());
        activity?.SetTag(Telemetry.EventAttempt, message.Attempts);
        return activity;
    }

    private void Record(Activity? activity, OutboxMessage message, string destination, TimeSpan elapsed, string outcome, string? errorType)
    {
        activity?.SetTag(Telemetry.Outcome, outcome);

        var tags = new TagList
        {
            { Telemetry.EventName, message.EventType },
            { Telemetry.EventDestination, destination },
            { Telemetry.Outcome, outcome },
        };
        if (errorType is not null)
        {
            tags.Add(Telemetry.ErrorType, errorType);
        }

        metrics.DeliveryDuration.Record(elapsed.TotalSeconds, tags);
    }

    private async Task RunHandlerAsync(OutboxMessage message, string handlerName, CancellationToken cancellationToken)
    {
        var eventType = registry.EventType(message.EventType);
        var handlerType = registry.HandlerType(handlerName);
        var @event = JsonSerializer.Deserialize(message.Payload, eventType, options.SerializerOptions) ?? throw new InvalidOperationException($"The payload of {message.EventType} is empty.");
        var invoker = EventHandlerInvoker.For(eventType);

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<CurrentUser>().Principal = UserOf(message);
        services.GetRequiredService<CurrentEvent>().Message = message;
        var events = services.GetRequiredService<EventCollector>();
        var outbox = services.GetRequiredService<IOutbox>();

        // The removal of its row, the handler's changes and its own events commit together. Removing the row first
        // locks it, so another instance of the app that claimed it too waits, finds it gone, and leaves it.
        var transactions = services.GetRequiredService<ITransactionProvider>();
        var raisedEvents = await services.GetRequiredService<CachedResponses>().ForgetAfterAsync(handlerName, () => transactions.RunCommandAsync(async () =>
        {
            if (!await outbox.RemoveAsync(message.Id, cancellationToken)) throw new DeliveredElsewhereException();

            var (_, raised) = await events.CollectAsync(message.Depth + 1, async () =>
            {
                await invoker.InvokeAsync(services.GetRequiredService(handlerType), @event, cancellationToken);
                return true;
            }, cancellationToken);
            return raised;
        }, cancellationToken));

        if (raisedEvents)
        {
            signal.Notify();
        }
    }

    private async Task PublishAsync(OutboxMessage message, Activity? activity, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var publisher = services.GetService<IEventPublisher>() ?? throw new InvalidOperationException($"{message.EventType} is waiting for a publisher, and the Dispatcher has none.");

        // Another instance may have published it too; the receiving side skips an event it has stored already.
        // Without a span of its own, the event still carries the trace it was raised in.
        var envelope = new EventEnvelope(message.EventId, message.EventType, message.Payload, message.UserId, message.UserName, message.Depth)
        {
            TraceParent = activity?.Id ?? message.TraceParent,
        };
        await publisher.PublishAsync(envelope, cancellationToken);

        // The broker has it: also when the app stops right now.
        await services.GetRequiredService<IOutbox>().RemoveAsync(message.Id, CancellationToken.None);
    }

    // Only the id and the name travel with an event: the roles and other claims may be stale by the time it is delivered.
    private static ClaimsPrincipal UserOf(OutboxMessage message)
    {
        if (message.UserId is not { } userId) return new ClaimsPrincipal(new ClaimsIdentity());

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
        if (message.UserName is { } userName)
        {
            claims.Add(new Claim(ClaimTypes.Name, userName));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Net.Dispatcher.Events"));
    }

    private static string Describe(Exception exception)
    {
        var description = $"{exception.GetType().FullName}: {exception.Message}";
        return description.Length <= MaxErrorLength ? description : description[..MaxErrorLength];
    }
}

/// <summary>Calls a handler for an event whose type is only known at runtime: one instance per event type, created once.</summary>
internal abstract class EventHandlerInvoker
{
    private static readonly ConcurrentDictionary<Type, EventHandlerInvoker> invokers = new();

    public static EventHandlerInvoker For(Type eventType) =>
        invokers.GetOrAdd(eventType, type => (EventHandlerInvoker)Activator.CreateInstance(typeof(EventHandlerInvoker<>).MakeGenericType(type))!);

    public abstract Task InvokeAsync(object handler, object @event, CancellationToken cancellationToken);
}

internal sealed class EventHandlerInvoker<TEvent> : EventHandlerInvoker
    where TEvent : IEvent
{
    public override Task InvokeAsync(object handler, object @event, CancellationToken cancellationToken) =>
        ((IEventHandler<TEvent>)handler).HandleAsync((TEvent)@event, cancellationToken);
}

internal static partial class EventLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "{Event} delivered to {Destination} in {ElapsedMilliseconds:0} ms")]
    public static partial void Delivered(ILogger logger, string @event, string destination, double elapsedMilliseconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Event} for {Destination} was delivered by another instance of the app")]
    public static partial void DeliveredElsewhere(ILogger logger, string @event, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Event} could not be delivered to {Destination} (attempt {Attempt}); trying again at {RetryAt:u}")]
    public static partial void Failed(ILogger logger, Exception exception, string @event, string destination, int attempt, DateTime retryAt);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Event} could not be delivered to {Destination} after {Attempts} attempts; the Dispatcher gave up on it")]
    public static partial void GaveUp(ILogger logger, Exception exception, string @event, string destination, int attempts);

    [LoggerMessage(Level = LogLevel.Error, Message = "The failure of {Event} for {Destination} could not be stored in the outbox; it is tried again once its claim passes")]
    public static partial void CannotRecordFailure(ILogger logger, Exception exception, string @event, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Events that were claimed and not delivered could not be given back; they are delivered once their claim passes")]
    public static partial void CannotGiveBack(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} deliveries that were given up are tried again")]
    public static partial void RetryingGivenUp(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delivery {OutboxMessageId}, which was given up, was removed from the outbox")]
    public static partial void RemovedGivenUp(ILogger logger, Guid outboxMessageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The outbox has no inbox: an event that a broker brings again after its handler ran, runs that handler again. Add the inbox table to prevent it")]
    public static partial void NoInbox(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The inbox could not be cleaned up; trying again in an hour")]
    public static partial void InboxCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The outbox could not be read; trying again after the polling interval")]
    public static partial void OutboxFailed(ILogger logger, Exception exception);
}

/// <summary>The row of an event for a handler was gone when its delivery began: another instance of the app delivered it.</summary>
internal sealed class DeliveredElsewhereException() : Exception("Another instance of the app delivered this event.");
