namespace Net.Dispatcher.Steps;

/// <summary>Runs every validator of the Request. Throws <see cref="InvalidRequestException"/>.</summary>
internal sealed class ValidationStep<TRequest, TResponse>(IEnumerable<IRequestValidator<TRequest>> validators) : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        var errors = await RequestValidation.ValidateAsync(request, validators, cancellationToken);
        if (errors is not []) throw new InvalidRequestException(errors);

        return await next();
    }
}

internal static class RequestValidation
{
    public static async Task<IReadOnlyList<ValidationError>> ValidateAsync<TRequest>(TRequest request, IEnumerable<IRequestValidator<TRequest>> validators, CancellationToken cancellationToken)
    {
        var errors = new List<ValidationError>();
        foreach (var validator in validators)
        {
            errors.AddRange(await validator.ValidateAsync(request, cancellationToken));
        }

        return errors;
    }
}
