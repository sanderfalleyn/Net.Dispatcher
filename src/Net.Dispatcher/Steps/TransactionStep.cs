namespace Net.Dispatcher.Steps;

/// <summary>Runs a Command, or a Request that only reads, through the app's <see cref="ITransactionProvider"/>.</summary>
internal sealed class TransactionStep<TRequest, TResponse>(ITransactionProvider transactions) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };

    public Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken) =>
        isCommand ? transactions.RunCommandAsync(next, cancellationToken) : transactions.RunReadAsync(next, cancellationToken);
}

/// <summary>The provider until the app chooses one: no Request gets a transaction.</summary>
internal sealed class NoTransactions : ITransactionProvider
{
    public Task<TResponse> RunCommandAsync<TResponse>(Func<Task<TResponse>> command, CancellationToken cancellationToken) => command();

    public Task<TResponse> RunReadAsync<TResponse>(Func<Task<TResponse>> read, CancellationToken cancellationToken) => read();
}
