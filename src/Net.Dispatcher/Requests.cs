namespace Net.Dispatcher;

/// <summary>
/// What the UI sends through the <see cref="IDispatcher"/> to one Feature.
/// A Request that only reads implements this interface directly; a Request that changes state is a Command.
/// </summary>
/// <typeparam name="TResponse">What the Handler gives back.</typeparam>
public interface IRequest<TResponse>;

/// <summary>A Request that changes state and gives back a Response, such as a new id. It runs in a transaction.</summary>
/// <typeparam name="TResponse">What the Handler gives back.</typeparam>
public interface ICommand<TResponse> : IRequest<TResponse>;

/// <summary>A Request that changes state and gives nothing back. It runs in a transaction.</summary>
public interface ICommand : ICommand<NoResponse>;

/// <summary>What a Command without a Response produces inside the pipeline.</summary>
public readonly record struct NoResponse;
