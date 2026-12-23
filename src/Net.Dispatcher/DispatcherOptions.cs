using System.Reflection;

namespace Net.Dispatcher;

/// <summary>Options for <c>AddDispatcher</c>.</summary>
public sealed class DispatcherOptions
{
    private readonly List<Type> steps = [];
    private readonly List<Assembly> assemblies = [];

    internal IReadOnlyList<Assembly> Assemblies => assemblies;

    internal IReadOnlyList<Type> Steps => steps;

    internal bool UsesRequestScope { get; private set; }

    internal Type? AuthorizationProvider { get; private set; }

    /// <summary>Also registers the Features in <paramref name="assembly"/>, next to those in the assembly that AddDispatcher gets.</summary>
    /// <param name="assembly">Another assembly with Features.</param>
    /// <returns>These options, to add more assemblies.</returns>
    public DispatcherOptions AddAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        assemblies.Add(assembly);
        return this;
    }

    /// <summary>
    /// Lets <typeparamref name="TProvider"/>, registered as a scoped service, decide for every Request whether the current
    /// user may send it, instead of the [Authorize] and [AllowAnonymous] attributes. A Request then needs neither attribute,
    /// and the Dispatcher no longer uses the ASP.NET Core policies. Every <see cref="IRequestAuthorizer{TRequest}"/> still
    /// runs after it.
    /// </summary>
    /// <typeparam name="TProvider">The provider.</typeparam>
    /// <returns>These options.</returns>
    /// <exception cref="InvalidOperationException">A provider was chosen already.</exception>
    public DispatcherOptions AuthorizeWith<TProvider>()
        where TProvider : class, IAuthorizationProvider
    {
        if (AuthorizationProvider is not null) throw new InvalidOperationException($"The Dispatcher already authorizes with {AuthorizationProvider.Name}; choose one provider.");

        AuthorizationProvider = typeof(TProvider);
        return this;
    }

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
