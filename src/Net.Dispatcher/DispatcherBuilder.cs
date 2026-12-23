using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Net.Dispatcher;

/// <summary>
/// What AddDispatcher returns: chooses how Commands run their transaction, such as WithEntityFrameworkCore, and which
/// validators run, such as WithFluentValidation and WithValidation. Most of those methods come from the other Net.Dispatcher packages.
/// </summary>
public sealed class DispatcherBuilder
{
    private Type? transactionProvider;

    // Internal: only AddDispatcher creates one.
    internal DispatcherBuilder(IServiceCollection services, IReadOnlyList<Type> types)
    {
        Services = services;
        Types = types;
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
}
