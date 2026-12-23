using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Net.Dispatcher.Events;

namespace Net.Dispatcher;

/// <summary>
/// What AddDispatcher returns: chooses how Commands run their transaction, such as WithEntityFrameworkCore, which
/// validators run, such as WithFluentValidation and WithValidation, and whether Commands raise events, with WithEvents.
/// Many of those methods come from the other Net.Dispatcher packages.
/// </summary>
public sealed class DispatcherBuilder
{
    private readonly EventRegistry eventRegistry;
    private readonly EventOptions eventOptions;
    private Type? transactionProvider;
    private Type? eventPublisher;

    // Internal: only AddDispatcher creates one.
    internal DispatcherBuilder(IServiceCollection services, IReadOnlyList<Type> types, EventRegistry eventRegistry, EventOptions eventOptions)
    {
        Services = services;
        Types = types;
        this.eventRegistry = eventRegistry;
        this.eventOptions = eventOptions;
    }

    /// <summary>The app's services.</summary>
    public IServiceCollection Services { get; }

    /// <summary>The types that AddDispatcher registered the Features from, for a package that registers more of them, such as their Validators.</summary>
    public IReadOnlyList<Type> Types { get; }

    /// <summary>
    /// Runs every Request through <typeparamref name="TProvider"/>, which is registered as a scoped service.
    /// The With methods of the other Net.Dispatcher packages call this; call it yourself for a provider of your own.
    /// </summary>
    /// <typeparam name="TProvider">The provider.</typeparam>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A provider was chosen already.</exception>
    public DispatcherBuilder WithTransactions<TProvider>()
        where TProvider : class, ITransactionProvider
    {
        if (transactionProvider is not null) throw new InvalidOperationException($"The Dispatcher already runs its transactions with {transactionProvider.Name}; choose one provider.");

        transactionProvider = typeof(TProvider);
        Services.Replace(ServiceDescriptor.Scoped<ITransactionProvider, TProvider>());
        return this;
    }

    /// <summary>
    /// Checks every Request with <typeparamref name="TProvider"/>, registered as a scoped service, next to the validators
    /// of each Request, such as those of WithFluentValidation. Add as many providers as you like; one added twice runs once.
    /// </summary>
    /// <typeparam name="TProvider">The provider.</typeparam>
    /// <returns>This builder.</returns>
    public DispatcherBuilder WithValidation<TProvider>()
        where TProvider : class, IValidationProvider
    {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<IValidationProvider, TProvider>());
        return this;
    }

    /// <summary>
    /// Lets Commands raise events through <see cref="IEvents"/>, and registers every <see cref="IEventHandler{TEvent}"/>
    /// among <see cref="Types"/>. The events go into the outbox of the transaction provider, in the transaction of the
    /// Command, and a background service delivers them after the commit. The app refuses to start when the provider has
    /// no outbox.
    /// </summary>
    /// <param name="configure">Changes how events are delivered.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">
    /// WithEvents was called already, or a name of <see cref="EventNameAttribute"/> or <see cref="EventHandlerNameAttribute"/>
    /// is invalid or taken by another event or handler; the message lists every problem.
    /// </exception>
    /// <exception cref="ArgumentException">An option is out of range.</exception>
    public DispatcherBuilder WithEvents(Action<EventOptions>? configure = null)
    {
        if (eventRegistry.IsEnabled) throw new InvalidOperationException("WithEvents was called already.");

        var chosen = new EventOptions();
        configure?.Invoke(chosen);
        Validate(chosen, nameof(configure));
        eventOptions.CopyFrom(chosen);

        eventRegistry.Enable(Types);
        foreach (var handler in eventRegistry.HandlerTypes)
        {
            Services.AddScoped(handler);
        }

        Services.AddHostedService<OutboxDeliveryService>();
        return this;
    }

    /// <summary>
    /// Stores events in <typeparamref name="TOutbox"/>, registered as a scoped service, instead of the outbox of the
    /// transaction provider: for a provider of your own. It must work in the transaction of that provider.
    /// </summary>
    /// <typeparam name="TOutbox">The outbox.</typeparam>
    /// <returns>This builder.</returns>
    public DispatcherBuilder WithOutbox<TOutbox>()
        where TOutbox : class, IOutbox
    {
        Services.Replace(ServiceDescriptor.Scoped<IOutbox, TOutbox>());
        return this;
    }

    /// <summary>
    /// Sends every event to a message broker through <typeparamref name="TPublisher"/>, registered as a singleton, instead
    /// of to the app's own handlers: the broker brings it to them. WithRabbitMq calls this.
    /// </summary>
    /// <typeparam name="TPublisher">The publisher.</typeparam>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">WithEvents was not called first, or a publisher was chosen already.</exception>
    public DispatcherBuilder WithEventPublisher<TPublisher>()
        where TPublisher : class, IEventPublisher
    {
        if (!eventRegistry.IsEnabled) throw new InvalidOperationException("Call WithEvents() before choosing where events are published.");
        if (eventPublisher is not null) throw new InvalidOperationException($"The Dispatcher already publishes its events with {eventPublisher.Name}; choose one publisher.");

        eventPublisher = typeof(TPublisher);
        Services.AddSingleton<IEventPublisher, TPublisher>();
        return this;
    }

    private static void Validate(EventOptions options, string parameter)
    {
        if (options.PollingInterval <= TimeSpan.Zero) throw new ArgumentException("PollingInterval must be positive.", parameter);
        if (options.LockDuration <= TimeSpan.Zero) throw new ArgumentException("LockDuration must be positive.", parameter);
        if (options.BatchSize < 1) throw new ArgumentException("BatchSize must be at least 1.", parameter);
        if (options.MaxAttempts < 1) throw new ArgumentException("MaxAttempts must be at least 1.", parameter);
        if (options.MaxDepth < 1) throw new ArgumentException("MaxDepth must be at least 1.", parameter);
        if (options.RetryDelay is null) throw new ArgumentException("RetryDelay must be set.", parameter);
        if (options.RememberReceivedFor <= TimeSpan.Zero) throw new ArgumentException("RememberReceivedFor must be positive.", parameter);
        if (options.SerializerOptions is null) throw new ArgumentException("SerializerOptions must be set.", parameter);
    }
}
