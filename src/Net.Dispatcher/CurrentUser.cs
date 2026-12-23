using System.Security.Claims;

namespace Net.Dispatcher;

/// <summary>The user on whose behalf the current Request runs. Handlers and Validators inject it.</summary>
public interface ICurrentUser
{
    /// <summary>The user's claims, copied from the circuit's <c>AuthenticationStateProvider</c>.</summary>
    ClaimsPrincipal Principal { get; }

    /// <summary>Whether the user signed in.</summary>
    bool IsAuthenticated { get; }

    /// <summary>The <see cref="ClaimTypes.NameIdentifier"/> claim, or null when the user did not sign in or has no such claim.</summary>
    string? Id { get; }
}

internal sealed class CurrentUser : ICurrentUser
{
    public ClaimsPrincipal Principal { get; set; } = new(new ClaimsIdentity());

    public bool IsAuthenticated => Principal.Identity is { IsAuthenticated: true };

    public string? Id => Principal.FindFirstValue(ClaimTypes.NameIdentifier);
}
