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

        var policy = await rules.PolicyAsync(policyProvider)
            ?? throw new InvalidOperationException($"{RequestNames.Of(typeof(TRequest))} has neither [Authorize] nor [AllowAnonymous].");

        var result = await authorizationService.AuthorizeAsync(currentUser.Principal, request, policy);
        return result.Succeeded;
    }
}

/// <summary>The authorization attributes on a Request type, read once.</summary>
/// <param name="AllowAnonymous">Whether it has [AllowAnonymous], which wins from the others.</param>
/// <param name="Authorize">Every [Authorize].</param>
/// <param name="Requirements">Attributes that bring requirements of their own, such as [MinimumAge(18)].</param>
internal sealed record AuthorizationRules(bool AllowAnonymous, IReadOnlyList<IAuthorizeData> Authorize, IReadOnlyList<IAuthorizationRequirementData> Requirements)
{
    private static readonly ConcurrentDictionary<Type, AuthorizationRules> cache = new();

    public bool IsDeclared => AllowAnonymous || Authorize is not [] || Requirements is not [];

    public static AuthorizationRules Of(Type requestType) => cache.GetOrAdd(requestType, type =>
    {
        var attributes = type.GetCustomAttributes(inherit: true);
        return new(attributes.OfType<IAllowAnonymous>().Any(), attributes.OfType<IAuthorizeData>().ToArray(), attributes.OfType<IAuthorizationRequirementData>().ToArray());
    });

    /// <summary>Everything the attributes ask for in one policy, as the authorization middleware does for an endpoint; null when they ask for nothing.</summary>
    public async Task<AuthorizationPolicy?> PolicyAsync(IAuthorizationPolicyProvider policyProvider)
    {
        var policy = await AuthorizationPolicy.CombineAsync(policyProvider, Authorize);
        var requirements = Requirements.SelectMany(data => data.GetRequirements()).ToArray();
        if (requirements is []) return policy;

        var own = new AuthorizationPolicyBuilder().AddRequirements(requirements).Build();
        return policy is null ? own : AuthorizationPolicy.Combine(policy, own);
    }
}
