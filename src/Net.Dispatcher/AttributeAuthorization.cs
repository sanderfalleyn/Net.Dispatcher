using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;

namespace Net.Dispatcher;

/// <summary>
/// The provider until the app chooses one: checks the [Authorize] or [AllowAnonymous] of the Request against the app's
/// policies, with the Request as the resource, so an <c>AuthorizationHandler&lt;TRequirement, TResource&gt;</c> can look at its data.
/// </summary>
internal sealed class AttributeAuthorization(
    IAuthorizationService authorizationService,
    IAuthorizationPolicyProvider policyProvider,
    ICurrentUser currentUser) : IAuthorizationProvider
{
    public async Task<bool> IsAllowedAsync<TRequest>(TRequest request, CancellationToken cancellationToken)
    {
        var rules = AuthorizationRules.Of(typeof(TRequest));
        if (rules.AllowAnonymous) return true;

        var policy = await AuthorizationPolicy.CombineAsync(policyProvider, rules.Authorize)
            ?? throw new InvalidOperationException($"{RequestNames.Of(typeof(TRequest))} has neither [Authorize] nor [AllowAnonymous].");

        var result = await authorizationService.AuthorizeAsync(currentUser.Principal, request, policy);
        return result.Succeeded;
    }
}

/// <summary>The authorization attributes on a Request type, read once.</summary>
internal sealed record AuthorizationRules(bool AllowAnonymous, IReadOnlyList<IAuthorizeData> Authorize)
{
    private static readonly ConcurrentDictionary<Type, AuthorizationRules> cache = new();

    public bool IsDeclared => AllowAnonymous || Authorize is not [];

    public static AuthorizationRules Of(Type requestType) => cache.GetOrAdd(requestType, type =>
    {
        var attributes = type.GetCustomAttributes(inherit: true);
        return new(attributes.OfType<IAllowAnonymous>().Any(), attributes.OfType<IAuthorizeData>().ToArray());
    });
}
