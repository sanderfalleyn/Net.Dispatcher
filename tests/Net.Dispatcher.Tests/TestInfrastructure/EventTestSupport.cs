using System.Collections.Concurrent;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>A clock that stands still until a test moves it.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public DateTime UtcNow => Now.UtcDateTime;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>What an event handler saw: which event, and as which user.</summary>
public sealed record Delivery(string Handler, string Subject, bool IsAuthenticated, string? UserId, string? UserName, bool IsAdmin);

/// <summary>The deliveries of one test app, in the order the handlers ran.</summary>
public sealed class Deliveries
{
    private readonly ConcurrentQueue<Delivery> deliveries = new();

    public IReadOnlyList<Delivery> All => [.. deliveries];

    public void Record(string handler, string subject, ICurrentUser user) =>
        deliveries.Enqueue(new Delivery(handler, subject, user.IsAuthenticated, user.Id, user.Principal.Identity?.Name, user.Principal.IsInRole(Users.AdminRole)));

    public IReadOnlyList<string> Of(string handler) => [.. deliveries.Where(delivery => delivery.Handler == handler).Select(delivery => delivery.Subject)];
}

/// <summary>Makes a handler fail for a subject as often as a test says.</summary>
public sealed class FailurePlan
{
    private readonly ConcurrentDictionary<string, int> failures = new();

    /// <summary>What the handler of EventTestFeatures.DoWork does with a subject, on which attempt.</summary>
    public Func<string, int, CancellationToken, Task> Work { get; set; } = (_, _, _) => Task.CompletedTask;

    public void Fail(string subject, int times) => failures[subject] = times;

    public bool ShouldFail(string subject)
    {
        if (!failures.TryGetValue(subject, out var left) || left <= 0) return false;

        failures[subject] = left - 1;
        return true;
    }
}

/// <summary>A broker in memory: keeps what it is given, or refuses it as often as a test says.</summary>
public sealed class RecordingPublisher : IEventPublisher
{
    private readonly ConcurrentQueue<EventEnvelope> published = new();

    public int Refusals { get; set; }

    public IReadOnlyList<EventEnvelope> Published => [.. published];

    public Task PublishAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        if (Refusals > 0)
        {
            Refusals--;
            throw new InvalidOperationException("The broker refused the event.");
        }

        published.Enqueue(envelope);
        return Task.CompletedTask;
    }
}

/// <summary>An outbox of an app's own, from before IOutbox had members for the health check and IGivenUpEvents.</summary>
public sealed class MinimalOutbox : IOutbox
{
    public Task AddAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int count, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<OutboxMessage>>([]);

    public Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task FailAsync(Guid id, string error, DateTime? nextAttemptAt, CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class Eventually
{
    /// <summary>Waits until <paramref name="condition"/> holds, for something a background service does.</summary>
    public static async Task HoldsAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Waited in vain until {what}.");

            await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Waits until <paramref name="condition"/> holds, for something a background service does.</summary>
    public static async Task HoldsAsync(Func<Task<bool>> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Waited in vain until {what}.");

            await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        }
    }
}
