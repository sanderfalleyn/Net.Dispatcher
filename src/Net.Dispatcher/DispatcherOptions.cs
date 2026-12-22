namespace Net.Dispatcher;

/// <summary>Options for <c>AddDispatcher</c>.</summary>
public sealed class DispatcherOptions
{
    private readonly List<Type> steps = [];

    internal IReadOnlyList<Type> Steps => steps;

    internal bool UsesRequestScope { get; private set; }

    /// <summary>
    /// For a Web API: every Request runs in the scope of the HTTP request that sends it, as the user of
    /// <c>HttpContext.User</c>, so the Requests of one HTTP request share its DbContext. Without this option every
    /// Request gets a scope of its own and the user of the Blazor circuit, which Blazor Server needs.
    /// </summary>
    /// <returns>These options.</returns>
    public DispatcherOptions UseRequestScope()
    {
        UsesRequestScope = true;
        return this;
    }

    /// <summary>
    /// Adds your own Pipeline step: an open generic class, such as <c>typeof(AuditStep&lt;,&gt;)</c>, that implements
    /// <see cref="IPipelineStep{TRequest, TResponse}"/>. Your steps run after the built-in ones, in the order you add them:
    /// after authorization and validation, and inside the transaction of a Command.
    /// </summary>
    /// <param name="stepType">The open generic step class.</param>
    /// <returns>These options, to add more steps.</returns>
    /// <exception cref="ArgumentException"><paramref name="stepType"/> is not such a class.</exception>
    public DispatcherOptions AddStep(Type stepType)
    {
        ArgumentNullException.ThrowIfNull(stepType);
        if (!IsPipelineStep(stepType)) throw new ArgumentException($"{stepType} is not an open generic class with two type parameters that implements IPipelineStep<TRequest, TResponse>, such as typeof(AuditStep<,>).", nameof(stepType));

        steps.Add(stepType);
        return this;
    }

    private static bool IsPipelineStep(Type type) =>
        type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: true }
        && type.GetGenericArguments().Length == 2
        && type.GetInterfaces().Any(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IPipelineStep<,>));
}
