using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Net.Dispatcher;

/// <summary>Runs the FluentValidation Validators of the Dispatcher's Requests.</summary>
public static class FluentValidationDispatcherBuilderExtensions
{
    /// <summary>
    /// Registers every <see cref="IValidator{T}"/> among the types of AddDispatcher, such as a Validator nested in its
    /// Feature, and runs the Validators of a Request in the validation step. Their errors end up in
    /// <see cref="InvalidRequestException.Errors"/>. A <see cref="ValidationException"/> that a Handler throws, for
    /// instance from <c>ValidateAndThrowAsync</c>, becomes an <see cref="InvalidRequestException"/> too.
    /// </summary>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static DispatcherBuilder WithFluentValidation(this DispatcherBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        foreach (var type in builder.Types)
        {
            foreach (var contract in type.GetInterfaces().Where(IsValidator))
            {
                builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped(contract, type));
            }
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestValidator<>), typeof(FluentValidationRequestValidator<>)));

        // Added after the built-in steps, so it wraps the Handler and the steps of the app that came before it.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IPipelineStep<,>), typeof(FluentValidationExceptionStep<,>)));
        return builder;
    }

    private static bool IsValidator(Type contract) =>
        contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IValidator<>);
}

internal sealed class FluentValidationRequestValidator<TRequest>(IEnumerable<IValidator<TRequest>> validators) : IRequestValidator<TRequest>
{
    public async Task<IReadOnlyList<ValidationError>> ValidateAsync(TRequest request, CancellationToken cancellationToken)
    {
        var errors = new List<ValidationError>();
        foreach (var validator in validators)
        {
            var result = await validator.ValidateAsync(request, cancellationToken);
            errors.AddRange(FluentValidationErrors.Of(result.Errors));
        }

        return errors;
    }
}

internal sealed class FluentValidationExceptionStep<TRequest, TResponse> : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        try
        {
            return await next();
        }
        catch (ValidationException exception)
        {
            // new ValidationException("Not today.") has a message and no failures.
            var errors = FluentValidationErrors.Of(exception.Errors);
            throw new InvalidRequestException(errors is [] ? [new ValidationError("", exception.Message)] : errors);
        }
    }
}

internal static class FluentValidationErrors
{
    public static IReadOnlyList<ValidationError> Of(IEnumerable<FluentValidation.Results.ValidationFailure> failures) =>
        failures.Select(failure => new ValidationError(failure.PropertyName, failure.ErrorMessage)).ToList();
}
