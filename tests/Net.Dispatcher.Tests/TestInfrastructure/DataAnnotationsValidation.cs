using System.ComponentModel.DataAnnotations;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>The validation provider of the README: checks the DataAnnotations attributes of every Request.</summary>
public sealed class DataAnnotationsValidation : IValidationProvider
{
    public Task<IReadOnlyList<ValidationError>> ValidateAsync<TRequest>(TRequest request, CancellationToken cancellationToken)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request!, new ValidationContext(request!), results, validateAllProperties: true);

        return Task.FromResult<IReadOnlyList<ValidationError>>(results
            .SelectMany(result => result.MemberNames.DefaultIfEmpty("").Select(member => new ValidationError(member, result.ErrorMessage ?? "")))
            .ToList());
    }
}
