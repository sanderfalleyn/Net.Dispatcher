using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Net.Dispatcher.Events;
using Net.Dispatcher.Http;
using Net.Dispatcher.Steps;

namespace Net.Dispatcher;

/// <summary>Registers the Dispatcher.</summary>
public static class DispatcherServiceCollectionExtensions
{
    private static readonly HashSet<Type> handlerContracts =
    [
        typeof(IRequestHandler<,>),
        typeof(ICommandHandler<,>),
        typeof(ICommandHandler<>),
    ];

    /// <summary>
    /// Registers the Dispatcher and every Handler, <see cref="IRequestValidator{TRequest}"/>, <see cref="IRequestAuthorizer{TRequest}"/>
    /// and Query in <paramref name="assembly"/>.
    /// A Query is a class whose name ends in "Query"; it is registered as itself.
    /// Throws when a Request has no Handler, or more than one, so the app refuses to start; and when it has neither [Authorize]
    /// nor [AllowAnonymous], unless <see cref="DispatcherOptions.AuthorizeWith{TProvider}"/> chose a provider of your own.
    /// </summary>
    /// <remarks>
    /// Without a transaction provider, no Request gets a transaction: choose one on the builder this returns, such as
    /// WithEntityFrameworkCore from Net.Dispatcher.EntityFrameworkCore. FluentValidation Validators run with
    /// WithFluentValidation from Net.Dispatcher.FluentValidation, a validation provider of your own with WithValidation.
    /// </remarks>
    /// <param name="services">The app's services.</param>
    /// <param name="assembly">The assembly that holds the Features.</param>
    /// <param name="configure">Adds your own Pipeline steps, chooses your own authorization provider, or switches to the scope of the HTTP request for a Web API.</param>
    /// <returns>A builder to choose the transaction provider and the validators.</returns>
    /// <exception cref="InvalidOperationException">
    /// A Request breaks the rules above; the message lists every problem. Or AddDispatcher was called already: add the Features
    /// of another assembly with <see cref="DispatcherOptions.AddAssembly"/>.
    /// </exception>
    public static DispatcherBuilder AddDispatcher(this IServiceCollection services, Assembly assembly, Action<DispatcherOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return services.AddDispatcher(assembly.GetTypes(), configure);
    }

    internal static DispatcherBuilder AddDispatcher(this IServiceCollection services, IEnumerable<Type> types, Action<DispatcherOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(types);

        // A second call would put its own transactions, authorization and steps over those of the first.
        if (services.Any(service => service.ServiceType == typeof(DispatcherMode))) throw new InvalidOperationException("AddDispatcher was called already. Call it once, and add the Features of another assembly with options.AddAssembly(assembly).");

        var options = new DispatcherOptions();
        configure?.Invoke(options);

        var concrete = types.Concat(options.Assemblies.SelectMany(assembly => assembly.GetTypes())).Distinct()
            .Where(type => type is { IsAbstract: false, IsInterface: false })
            .Where(type => !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            .ToList();
        var candidates = concrete.Where(type => !type.IsGenericTypeDefinition).ToList();

        var checks = RequestChecks.Of(concrete);
        var problems = RequestCatalog.FindProblems(candidates, attributesAuthorize: options.AuthorizationProvider is null).Concat(checks.Problems).ToList();
        if (problems is not []) throw new InvalidOperationException($"The Dispatcher cannot start:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Select(problem => $"- {problem}"))}");

        foreach (var type in candidates)
        {
            foreach (var contract in type.GetInterfaces().Where(IsHandlerContract))
            {
                services.AddScoped(contract, type);
            }

            // A Request may have that name too, and is no service.
            if (type is { IsClass: true } && type.Name.EndsWith("Query", StringComparison.Ordinal) && !RequestShape.IsRequest(type))
            {
                services.AddScoped(type);
            }
        }

        services.TryAddEnumerable(checks.Services);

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
        services.AddScoped(typeof(IAuthorizationProvider), options.AuthorizationProvider ?? typeof(AttributeAuthorization));
        services.AddScoped<ITransactionProvider, NoTransactions>();

        // Spans need no service; the histograms are on a meter of the app's IMeterFactory.
        services.AddMetrics();
        services.TryAddSingleton<DispatcherMetrics>();

        // Events: inert until WithEvents.
        var eventRegistry = new EventRegistry();
        var eventOptions = new EventOptions();
        services.AddSingleton(eventRegistry);
        services.AddSingleton(eventOptions);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<OutboxSignal>();
        services.AddSingleton<OutboxDelivery>();
        services.AddSingleton<IEventReceiver, EventReceiver>();
        services.AddSingleton<IGivenUpEvents, GivenUpEvents>();
        services.AddScoped<IOutbox, NoOutbox>();
        services.AddScoped<EventCollector>();
        services.AddScoped<IEvents>(provider => provider.GetRequiredService<EventCollector>());
        services.AddScoped<CurrentEvent>();
        services.AddScoped<ICurrentEvent>(provider => provider.GetRequiredService<CurrentEvent>());

        // Idempotency: inert until WithIdempotency.
        services.AddSingleton<IdempotencyOptions>();
        services.AddScoped<IdempotencyContext>();
        services.AddScoped<IIdempotencyStore, NoIdempotencyStore>();

        // Caching: inert until a Request implements ICachedRequest.
        services.AddSingleton<ForgottenTags>();
        services.AddScoped<CachedResponses>();
        services.AddScoped<ICachedResponses>(provider => provider.GetRequiredService<CachedResponses>());
        if (candidates.Exists(typeof(ICachedRequest).IsAssignableFrom))
        {
            services.AddHostedService<CacheCheck>();
        }

        services.AddSingleton(new DispatcherMode(options.UsesRequestScope, AttributesAuthorize: options.AuthorizationProvider is null));

        // Pipeline steps, outermost first: the built-in ones, then the app's own.
        services.AddScoped(typeof(IPipelineStep<,>), typeof(DiagnosticsStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(AuthorizationStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(RepeatedCommandStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(ValidationStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(CachingStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(TransactionStep<,>));
        services.AddScoped(typeof(IPipelineStep<,>), typeof(HandledCommandStep<,>));
        foreach (var step in options.Steps)
        {
            services.AddScoped(typeof(IPipelineStep<,>), step);
        }

        return new DispatcherBuilder(services, candidates, eventRegistry, eventOptions);
    }

    /// <summary>
    /// For a Web API: turns the exceptions of a rejected Request into ProblemDetails responses. Call
    /// <c>app.UseExceptionHandler()</c> as well. An <see cref="InvalidRequestException"/> becomes 400 with the errors per field,
    /// a <see cref="ForbiddenException"/> 401 for an anonymous user and 403 otherwise, a <see cref="NotFoundException"/> 404,
    /// a <see cref="ConflictException"/> 409.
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

    private static bool IsHandlerContract(Type contract) =>
        contract.IsGenericType && handlerContracts.Contains(contract.GetGenericTypeDefinition());
}
