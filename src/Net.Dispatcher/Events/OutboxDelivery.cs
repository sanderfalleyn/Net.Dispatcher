using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Events;

/// <summary>
/// Delivers the rows of the outbox that are due: a row for a handler runs that handler in a scope and a transaction of its
/// own, a row for the publisher goes to the broker. A failed delivery is tried again later, until MaxAttempts.
/// </summary>
internal sealed class OutboxDelivery(
    IServiceScopeFactory scopes,
    EventRegistry registry,
    EventOptions options,
    TimeProvider time,
    OutboxSignal signal,
    ILogger<OutboxDelivery> logger)
{
    private const int MaxErrorLength = 2000;

    /// <summary>Claims a batch of due rows and delivers them; returns how many it claimed.</summary>
    public async Task<int> DeliverDueAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        IReadOnlyList<OutboxMessage> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<IOutbox>().ClaimAsync(options.BatchSize, now, now + options.LockDuration, cancellationToken);
        }

        foreach (var message in due)
        {
            await DeliverAsync(message, cancellationToken);
        }

        return due.Count;
    }

    private async Task DeliverAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var destination = message.Handler ?? "the publisher";
        try
        {
            if (message.Handler is { } handler)
            {
                await RunHandlerAsync(message, handler, cancellationToken);
            }
            else
            {
                await PublishAsync(message, cancellationToken);
            }

            EventLog.Delivered(logger, message.EventType, destination, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (DeliveredElsewhereException)
        {
            EventLog.DeliveredElsewhere(logger, message.EventType, destination);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            DateTime? nextAttemptAt = message.Attempts >= options.MaxAttempts ? null : time.GetUtcNow().UtcDateTime + options.RetryDelay(message.Attempts);
            if (nextAttemptAt is { } retryAt)
            {
                EventLog.Failed(logger, exception, message.EventType, destination, message.Attempts, retryAt);
            }
            else
            {
                EventLog.GaveUp(logger, exception, message.EventType, destination, message.Attempts);
            }

            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IOutbox>().FailAsync(message.Id, Describe(exception), nextAttemptAt, cancellationToken);
        }
    }

    private async Task RunHandlerAsync(OutboxMessage message, string handlerName, CancellationToken cancellationToken)
    {
        var eventType = registry.EventType(message.EventType);
        var handlerType = registry.HandlerType(handlerName);
        var @event = JsonSerializer.Deserialize(message.Payload, eventType) ?? throw new InvalidOperationException($"The payload of {message.EventType} is empty.");
        var invoker = EventHandlerInvoker.For(eventType);

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<CurrentUser>().Principal = UserOf(message);
        var events = services.GetRequiredService<EventCollector>();
        var outbox = services.GetRequiredService<IOutbox>();

        // The removal of its row, the handler's changes and its own events commit together. Removing the row first
        // locks it, so another instance of the app that claimed it too waits, finds it gone, and leaves it.
        var raisedEvents = await services.GetRequiredService<ITransactionProvider>().RunCommandAsync(async () =>
        {
            if (!await outbox.RemoveAsync(message.Id, cancellationToken)) throw new DeliveredElsewhereException();

            var (_, raised) = await events.CollectAsync(message.Depth + 1, async () =>
            {
                await invoker.InvokeAsync(services.GetRequiredService(handlerType), @event, cancellationToken);
                return true;
            }, cancellationToken);
            return raised;
        }, cancellationToken);

        if (raisedEvents)
        {
            signal.Notify();
        }
    }

    private async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var publisher = services.GetService<IEventPublisher>() ?? throw new InvalidOperationException($"{message.EventType} is waiting for a publisher, and the Dispatcher has none.");

        // Another instance may have published it too; the receiving side skips an event it has stored already.
        await publisher.PublishAsync(new EventEnvelope(message.EventId, message.EventType, message.Payload, message.UserId, message.UserName, message.Depth), cancellationToken);
        await services.GetRequiredService<IOutbox>().RemoveAsync(message.Id, cancellationToken);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "The outbox could not be read; trying again after the polling interval")]
    public static partial void OutboxFailed(ILogger logger, Exception exception);
}

/// <summary>The row of an event for a handler was gone when its delivery began: another instance of the app delivered it.</summary>
internal sealed class DeliveredElsewhereException() : Exception("Another instance of the app delivered this event.");
