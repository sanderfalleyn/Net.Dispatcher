using FluentValidation;
using FluentValidation.Results;

namespace Net.Dispatcher.Steps;

/// <summary>Runs every Validator of the Request. Throws <see cref="ValidationException"/>.</summary>
internal sealed class ValidationStep<TRequest, TResponse>(IEnumerable<IValidator<TRequest>> validators) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        var result = await RequestValidation.ValidateAsync(request, validators, cancellationToken);
        if (!result.IsValid) throw new ValidationException(result.Errors);

        return await next();
    }
}

internal static class RequestValidation
{
    public static async Task<ValidationResult> ValidateAsync<TRequest>(TRequest request, IEnumerable<IValidator<TRequest>> validators, CancellationToken cancellationToken)
    {
        var failures = new List<ValidationFailure>();
        foreach (var validator in validators)
        {
            var result = await validator.ValidateAsync(request, cancellationToken);
            failures.AddRange(result.Errors);
        }

        return new ValidationResult(failures);
    }
}
