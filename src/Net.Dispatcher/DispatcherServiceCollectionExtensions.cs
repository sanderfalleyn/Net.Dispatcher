using System.Reflection;
using System.Runtime.CompilerServices;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Http;
using Net.Dispatcher.Steps;

namespace Net.Dispatcher;

/// <summary>Registers the Dispatcher.</summary>
public static class DispatcherServiceCollectionExtensions
{
    private static readonly HashSet<Type> registeredContracts =
    [
        typeof(IRequestHandler<,>),
        typeof(ICommandHandler<,>),
        typeof(ICommandHandler<>),
        typeof(IValidator<>),
    ];

    /// <summary>
    /// Registers the Dispatcher and every Handler, Validator and Query in <paramref name="assembly"/>.
    /// A Query is a class whose name ends in "Query"; it is registered as itself.
    /// Throws when a Request has no Handler, more than one, or neither [Authorize] nor [AllowAnonymous], so the app refuses to start.
    /// </summary>
    /// <typeparam name="TDbContext">
    /// The DbContext in which a Command runs its transaction. Register it as a scoped service, as <c>AddDbContext</c> does.
    /// </typeparam>
    /// <param name="services">The app's services.</param>
    /// <param name="assembly">The assembly that holds the Features.</param>
    /// <param name="configure">Adds your own Pipeline steps, or switches to the scope of the HTTP request for a Web API.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException">A Request breaks the rules above; the message lists every problem.</exception>
    public static IServiceCollection AddDispatcher<TDbContext>(this IServiceCollection services, Assembly assembly, Action<DispatcherOptions>? configure = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return services.AddDispatcher<TDbContext>(assembly.GetTypes(), configure);
    }

    internal static IServiceCollection AddDispatcher<TDbContext>(this IServiceCollection services, IEnumerable<Type> types, Action<DispatcherOptions>? configure = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(types);

        var options = new DispatcherOptions();
        configure?.Invoke(options);

        var candidates = types
            .Where(type => type is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false })
            .Where(type => !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            .ToList();

        var problems = RequestCatalog.FindProblems(candidates);
        if (problems is not []) throw new InvalidOperationException($"The Dispatcher cannot start:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Select(problem => $"- {problem}"))}");

        foreach (var type in candidates)
        {
            foreach (var contract in type.GetInterfaces().Where(IsRegisteredContract))
            {
                services.AddScoped(contract, type);
            }

            if (type is { IsClass: true } && type.Name.EndsWith("Query", StringComparison.Ordinal))
            {
                services.AddScoped(type);
            }
        }

        if (options.UsesRequestScope)
        {
            services.AddHttpContextAccessor();
            services.AddScoped<IDispatcher, HttpRequestDispatcher>();
        }
        else
        {
            services.AddScoped<IDispatcher, CircuitDispatcher>();
        }

        services.AddScoped<CurrentUser>();
        services.AddScoped<ICurrentUser>(provider => provider.GetRequiredService<CurrentUser>());
        services.AddScoped<RequestAuthorizer>();
        services.AddScoped(provider => new DispatcherDbContext(provider.GetRequiredService<TDbContext>()));

        // Pipeline steps, outermost first: the built-in ones, then the app's own.
        services.AddScoped(typeof(IPipelineStep<,>), typeof(LoggingStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(AuthorizationStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(ValidationStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(TransactionStep<,>));
        foreach (var step in options.Steps)
        {
            services.AddScoped(typeof(IPipelineStep<,>), step);
        }

        return services;
    }

    /// <summary>
    /// For a Web API: turns the exceptions of a rejected Request into ProblemDetails responses. Call
    /// <c>app.UseExceptionHandler()</c> as well. A <see cref="ValidationException"/> becomes 400 with the errors per field,
    /// a <see cref="ForbiddenException"/> 401 for an anonymous user and 403 otherwise, a <see cref="NotFoundException"/> 404.
    /// Any other exception goes on to the next exception handler, and becomes a 500 unless one handles it.
    /// The exception middleware does not log a failure again that the Dispatcher has already logged.
    /// </summary>
    /// <param name="services">The app's services.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddDispatcherProblemDetails(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddProblemDetails();
        services.AddExceptionHandler<DispatcherExceptionHandler>();
        services.Configure<ExceptionHandlerOptions>(options => options.SuppressDiagnosticsCallback ??= DispatcherExceptionHandler.SuppressDiagnostics);
        return services;
    }

    private static bool IsRegisteredContract(Type contract) =>
        contract.IsGenericType && registeredContracts.Contains(contract.GetGenericTypeDefinition());
}
