using Net.Dispatcher.Events;

namespace Net.Dispatcher.Steps;

/// <summary>
/// Runs a Command, or a Request that only reads, through the app's <see cref="ITransactionProvider"/>. The events of a
/// Command go into the outbox in its transaction, and the delivery is woken after the commit.
/// </summary>
internal sealed class TransactionStep<TRequest, TResponse>(ITransactionProvider transactions, EventCollector events, OutboxSignal signal)
    : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };

    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        if (!isCommand) return await transactions.RunReadAsync(next, cancellationToken);

        var (response, raisedEvents) = await transactions.RunCommandAsync(() => events.CollectAsync(eventDepth: 1, next, cancellationToken), cancellationToken);
        if (raisedEvents)
        {
            signal.Notify();
        }

        return response;
    }
}

/// <summary>The provider until the app chooses one: no Request gets a transaction.</summary>
internal sealed class NoTransactions : ITransactionProvider
{
    public Task<TResponse> RunCommandAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken) => command();

    public Task<TResponse> RunReadAsync<TResponse>(Func<Task<TResponse>> read, CancellationToken cancellationToken) => read();
}
