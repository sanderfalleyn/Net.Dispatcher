using System.Security.Claims;

namespace Net.Dispatcher.Testing;

/// <summary>An <see cref="ICurrentUser"/> for the test of a Handler, a validator or an authorizer.</summary>
/// <param name="principal">The user.</param>
public sealed class FakeCurrentUser(ClaimsPrincipal principal) : ICurrentUser
{
    /// <summary>A user who did not sign in.</summary>
    public static FakeCurrentUser Anonymous => new(new ClaimsPrincipal(new ClaimsIdentity()));

    /// <inheritdoc />
    public ClaimsPrincipal Principal { get; } = principal;

    /// <inheritdoc />
    public bool IsAuthenticated => Principal.Identity is { IsAuthenticated: true };

    /// <inheritdoc />
    public string? Id => Principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    /// <summary>A user who signed in.</summary>
    /// <param name="id">The id: the claim <see cref="ClaimTypes.NameIdentifier"/>.</param>
    /// <param name="roles">The roles of the user.</param>
    /// <returns>The user.</returns>
    public static FakeCurrentUser SignedIn(string id, params IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(roles);

        return new FakeCurrentUser(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, id), .. roles.Select(role => new Claim(ClaimTypes.Role, role))],
            authenticationType: "Fake")));
    }
}
