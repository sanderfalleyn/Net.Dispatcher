using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher.Events;

/// <summary><see cref="IEventReceiver"/>: stores an event that a broker brings, in a transaction of its own.</summary>
internal sealed class EventReceiver(IServiceScopeFactory scopes, EventRegistry registry, TimeProvider time, OutboxSignal signal) : IEventReceiver
{
    public IReadOnlyList<EventSubscription> Subscriptions => registry.Subscriptions;

    public async Task ReceiveAsync(EventEnvelope envelope, string handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(handler);
        if (!registry.IsEnabled) throw new InvalidOperationException("An event arrived, but the Dispatcher has no events: call WithEvents() on the builder that AddDispatcher returns.");

        _ = registry.HandlerType(handler);
        var now = time.GetUtcNow().UtcDateTime;

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var outbox = services.GetRequiredService<IOutbox>();

        // A broker may bring an event twice.
        var stored = await services.GetRequiredService<ITransactionProvider>().RunCommandAsync(async () =>
        {
            if (await outbox.ContainsAsync(envelope.EventId, handler, cancellationToken)) return false;

            await outbox.AddAsync(
                [new OutboxMessage(Guid.CreateVersion7(), envelope.EventId, envelope.EventType, envelope.Payload, handler, envelope.UserId, envelope.UserName, envelope.Depth, now, Attempts: 0, NextAttemptAt: now, Error: null)
                {
                    TraceParent = envelope.TraceParent,
                }],
                cancellationToken);
            return true;
        }, cancellationToken);

        if (stored)
        {
            signal.Notify();
        }
    }
}
