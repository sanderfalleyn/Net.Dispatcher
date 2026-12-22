using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;

namespace Net.Dispatcher;

internal sealed class RequestAuthorizer(
    IAuthorizationService authorizationService,
    IAuthorizationPolicyProvider policyProvider,
    ICurrentUser currentUser)
{
    public async Task AuthorizeAsync(Type requestType)
    {
        var rules = AuthorizationRules.Of(requestType);
        if (rules.AllowAnonymous) return;

        var policy = await AuthorizationPolicy.CombineAsync(policyProvider, rules.Authorize)
            ?? throw new InvalidOperationException($"{RequestNames.Of(requestType)} has neither [Authorize] nor [AllowAnonymous].");

        var result = await authorizationService.AuthorizeAsync(currentUser.Principal, resource: null, policy);
        if (!result.Succeeded) throw new ForbiddenException(requestType);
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
