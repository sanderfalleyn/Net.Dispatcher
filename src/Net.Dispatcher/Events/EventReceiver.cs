using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Events;

/// <summary><see cref="IEventReceiver"/>: stores an event that a broker brings, in a transaction of its own.</summary>
internal sealed class EventReceiver(
    IServiceScopeFactory scopes,
    EventRegistry registry,
    EventOptions options,
    TimeProvider time,
    OutboxSignal signal,
    ILogger<EventReceiver> logger) : IEventReceiver
{
    private static readonly TimeSpan cleanupInterval = TimeSpan.FromHours(1);
    private long lastCleanup;
    private int toldThatThereIsNoInbox;

    public IReadOnlyList<EventSubscription> Subscriptions => registry.Subscriptions;

    public async Task ReceiveAsync(EventEnvelope envelope, string handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(handler);
        if (!registry.IsEnabled) throw new InvalidOperationException("An event arrived, but the Dispatcher has no events: call WithEvents() on the builder that AddDispatcher returns.");

        var earlierNames = EventNames.AliasesOf(registry.HandlerType(handler));
        var now = time.GetUtcNow().UtcDateTime;
        var message = new OutboxMessage(
            Guid.CreateVersion7(), envelope.EventId, envelope.EventType, envelope.Payload, handler, envelope.UserId, envelope.UserName,
            envelope.Depth, now, Attempts: 0, NextAttemptAt: now, Error: null)
        {
            TraceParent = envelope.TraceParent,
        };

        await using (var scope = scopes.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var outbox = services.GetRequiredService<IOutbox>();
            if (!outbox.RemembersReceived && Interlocked.Exchange(ref toldThatThereIsNoInbox, 1) is 0)
            {
                EventLog.NoInbox(logger);
            }

            // A broker may bring an event twice.
            var isNew = await services.GetRequiredService<ITransactionProvider>().RunCommandAsync(async () =>
            {
                // While a new version of the app starts, the old one may have handled it under the name it knows.
                foreach (var name in earlierNames)
                {
                    if (await outbox.HasReceivedAsync(envelope.EventId, name, cancellationToken)) return false;
                }

                return await outbox.ReceiveAsync(message, cancellationToken);
            }, cancellationToken);
            if (isNew)
            {
                signal.Notify();
            }
        }

        await ForgetOldEventsAsync(now, cancellationToken);
    }

    // The event is stored by now: a failure here must not bring it back.
    private async Task ForgetOldEventsAsync(DateTime now, CancellationToken cancellationToken)
    {
        var last = Interlocked.Read(ref lastCleanup);
        if (now.Ticks - last < cleanupInterval.Ticks || Interlocked.CompareExchange(ref lastCleanup, now.Ticks, last) != last) return;

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IOutbox>().ForgetReceivedAsync(now - options.RememberReceivedFor, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            EventLog.InboxCleanupFailed(logger, exception);
        }
    }
}
