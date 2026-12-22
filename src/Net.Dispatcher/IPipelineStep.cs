namespace Net.Dispatcher;

/// <summary>
/// One concern that the Dispatcher runs around every Handler, such as authorization or validation.
/// The built-in steps run first; your own steps, added with <see cref="DispatcherOptions.AddStep(Type)"/>, run after them.
/// Call <c>next</c> to continue, or throw to stop.
/// </summary>
/// <typeparam name="TRequest">The Request being sent.</typeparam>
/// <typeparam name="TResponse">What its Handler gives back.</typeparam>
public interface IPipelineStep<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <summary>Runs this step around the rest of the pipeline, which <paramref name="next"/> starts.</summary>
    Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken);
}
