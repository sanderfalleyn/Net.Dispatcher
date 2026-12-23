using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Net.Dispatcher.Testing;

/// <summary>
/// An <see cref="IDispatcher"/> for the test of a component or an endpoint: it answers what the test says, and keeps what was
/// sent. It runs no Handler, no validator and no authorization. A Command without a Response succeeds by default; any other
/// Request needs an answer first.
/// </summary>
/// <example>
/// <code>
/// var dispatcher = Services.AddFakeDispatcher(); // bUnit
/// dispatcher.Answer((GetTodo.Request request) => new GetTodo.Response(request.Id, "Milk"));
/// </code>
/// </example>
public sealed class FakeDispatcher : IDispatcher
{
    private readonly ConcurrentDictionary<Type, Func<object, Task<object?>>> answers = new();
    private readonly ConcurrentDictionary<Type, IReadOnlyList<ValidationError>> errors = new();
    private readonly ConcurrentDictionary<Type, ForbiddenException> forbidden = new();
    private readonly ConcurrentQueue<object> sent = new();

    /// <summary>Every Request that was sent, in order, the rejected ones included.</summary>
    public IReadOnlyList<object> Sent => [.. sent];

    /// <summary>Every <typeparamref name="TRequest"/> that was sent, in order.</summary>
    /// <typeparam name="TRequest">The type of the Request.</typeparam>
    /// <returns>The Requests.</returns>
    public IReadOnlyList<TRequest> SentOf<TRequest>() => [.. sent.OfType<TRequest>()];

    /// <summary>Answers every <typeparamref name="TRequest"/> from now on with what <paramref name="answer"/> returns, or throws.</summary>
    /// <typeparam name="TRequest">The type of the Request.</typeparam>
    /// <typeparam name="TResponse">Its Response.</typeparam>
    /// <param name="answer">Gives the Response, such as <c>(GetTodo.Request request) => new GetTodo.Response(request.Id)</c>.</param>
    /// <returns>This dispatcher, to go on.</returns>
    public FakeDispatcher Answer<TRequest, TResponse>(Func<TRequest, TResponse> answer)
        where TRequest : IRequest<TResponse>
    {
        ArgumentNullException.ThrowIfNull(answer);
        return AnswerAsync<TRequest, TResponse>(request => Task.FromResult(answer(request)));
    }

    /// <summary>
    /// Answers every <typeparamref name="TRequest"/> from now on when the task of <paramref name="answer"/> completes, such as
    /// that of a <see cref="TaskCompletionSource{TResult}"/>, to see what a component shows while it waits.
    /// </summary>
    /// <typeparam name="TRequest">The type of the Request.</typeparam>
    /// <typeparam name="TResponse">Its Response.</typeparam>
    /// <param name="answer">Gives the task.</param>
    /// <returns>This dispatcher, to go on.</returns>
    public FakeDispatcher AnswerAsync<TRequest, TResponse>(Func<TRequest, Task<TResponse>> answer)
        where TRequest : IRequest<TResponse>
    {
        ArgumentNullException.ThrowIfNull(answer);

        errors.TryRemove(typeof(TRequest), out _);
        forbidden.TryRemove(typeof(TRequest), out _);
        answers[typeof(TRequest)] = async request => await answer((TRequest)request);
        return this;
    }

    /// <summary>
    /// Rejects every <typeparamref name="TRequest"/> from now on with <paramref name="exception"/>, such as a
    /// <see cref="ForbiddenException"/>, a <see cref="NotFoundException"/> or a <see cref="ConflictException"/>. As with the
    /// real Dispatcher, <see cref="ValidateAsync"/> throws a <see cref="ForbiddenException"/> too.
    /// </summary>
    /// <typeparam name="TRequest">The type of the Request.</typeparam>
    /// <param name="exception">What <see cref="IDispatcher.SendAsync(ICommand, CancellationToken)"/> throws.</param>
    /// <returns>This dispatcher, to go on.</returns>
    public FakeDispatcher Reject<TRequest>(Exception exception)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(exception);

        errors.TryRemove(typeof(TRequest), out _);
        if (exception is ForbiddenException refusal)
        {
            forbidden[typeof(TRequest)] = refusal;
        }
        else
        {
            forbidden.TryRemove(typeof(TRequest), out _);
        }

        answers[typeof(TRequest)] = _ => Task.FromException<object?>(exception);
        return this;
    }

    /// <summary>
    /// Finds <paramref name="found"/> in every <typeparamref name="TRequest"/> from now on: <see cref="ValidateAsync"/>, which
    /// the forms of the Dispatcher call, returns them, and sending it throws an <see cref="InvalidRequestException"/>.
    /// </summary>
    /// <typeparam name="TRequest">The type of the Request.</typeparam>
    /// <param name="found">The errors; none makes it valid again.</param>
    /// <returns>This dispatcher, to go on.</returns>
    public FakeDispatcher Invalidate<TRequest>(params IReadOnlyList<ValidationError> found)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(found);

        errors[typeof(TRequest)] = found;
        return this;
    }

    /// <inheritdoc />
    public Task SendAsync(ICommand command, CancellationToken cancellationToken = default) => SendAsync<NoResponse>(command, cancellationToken);

    /// <inheritdoc />
    public async Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        sent.Enqueue(request);
        if (errors.TryGetValue(request.GetType(), out var found) && found is not []) throw new InvalidRequestException(found);
        if (answers.TryGetValue(request.GetType(), out var answer)) return (TResponse)(await answer(request))!;
        if (typeof(TResponse) == typeof(NoResponse)) return default!;

        var name = request.GetType().DeclaringType is { } feature ? $"{feature.Name}.{request.GetType().Name}" : request.GetType().Name;
        throw new InvalidOperationException($"The test has no answer for {name}: call dispatcher.Answer(({name} request) => ...) first.");
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ValidationError>> ValidateAsync(object request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (errors.TryGetValue(request.GetType(), out var found) && found is not []) return Task.FromResult(found);
        return forbidden.TryGetValue(request.GetType(), out var refusal) ? Task.FromException<IReadOnlyList<ValidationError>>(refusal) : Task.FromResult<IReadOnlyList<ValidationError>>([]);
    }
}

/// <summary>Registers the fakes.</summary>
public static class FakeDispatcherServiceCollectionExtensions
{
    /// <summary>Makes a <see cref="FakeDispatcher"/> the <see cref="IDispatcher"/> of <paramref name="services"/>, such as the Services of a bUnit test.</summary>
    /// <param name="services">The services of the test.</param>
    /// <returns>The fake, to give it answers.</returns>
    public static FakeDispatcher AddFakeDispatcher(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var dispatcher = new FakeDispatcher();
        services.Replace(ServiceDescriptor.Singleton<IDispatcher>(dispatcher));
        return dispatcher;
    }
}
