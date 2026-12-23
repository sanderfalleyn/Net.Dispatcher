using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Events;

/// <summary><see cref="IGivenUpEvents"/>: each call works on the outbox in a scope of its own.</summary>
internal sealed class GivenUpEvents(IServiceScopeFactory scopes, TimeProvider time, OutboxSignal signal, ILogger<GivenUpEvents> logger) : IGivenUpEvents
{
    public async Task<IReadOnlyList<OutboxMessage>> ListAsync(int count = 100, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        await using var scope = scopes.CreateAsyncScope();
        return await OutboxOf(scope).GetGivenUpAsync(count, cancellationToken);
    }

    public async Task<bool> RetryAsync(Guid id, CancellationToken cancellationToken = default) => await RetryGivenUpAsync(id, cancellationToken) > 0;

    public Task<int> RetryAllAsync(CancellationToken cancellationToken = default) => RetryGivenUpAsync(id: null, cancellationToken);

    public async Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (!await OutboxOf(scope).RemoveGivenUpAsync(id, cancellationToken)) return false;

        EventLog.RemovedGivenUp(logger, id);
        return true;
    }

    private static IOutbox OutboxOf(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<IOutbox>();

    private async Task<int> RetryGivenUpAsync(Guid? id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var count = await OutboxOf(scope).RetryGivenUpAsync(id, time.GetUtcNow().UtcDateTime, cancellationToken);
        if (count > 0)
        {
            EventLog.RetryingGivenUp(logger, count);
            signal.Notify();
        }

        return count;
    }
}
