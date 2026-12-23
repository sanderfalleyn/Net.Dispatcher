namespace Net.Dispatcher.Events;

/// <summary>The outbox until a transaction provider brings one: events cannot be stored.</summary>
internal sealed class NoOutbox : IOutbox
{
    public const string Problem =
        "Events need an outbox, and the Dispatcher has none: choose a transaction provider with one, such as WithEntityFrameworkCore, WithDapper or WithNHibernate, or WithOutbox for one of your own.";

    public Task AddAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task<bool> ContainsAsync(Guid eventId, string handler, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int count, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(Problem);

    public Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task FailAsync(Guid id, string error, DateTime? nextAttemptAt, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task<OutboxStatus> GetStatusAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task<IReadOnlyList<OutboxMessage>> GetGivenUpAsync(int count, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task<int> RetryGivenUpAsync(Guid? id, DateTime nextAttemptAt, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);

    public Task<bool> RemoveGivenUpAsync(Guid id, CancellationToken cancellationToken) => throw new InvalidOperationException(Problem);
}
