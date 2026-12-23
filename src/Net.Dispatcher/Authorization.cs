namespace Net.Dispatcher;

/// <summary>
/// Decides for every Request whether the current user may send it. Without one of your own, the Dispatcher checks the
/// [Authorize] or [AllowAnonymous] on the Request against the app's ASP.NET Core policies. Choose your own with
/// <see cref="DispatcherOptions.AuthorizeWith{TProvider}"/>; it then decides instead of those attributes, which a Request no
/// longer needs. It runs before validation, so it also gets Requests that are invalid. Inject <see cref="ICurrentUser"/> for the user.
/// </summary>
public interface IAuthorizationProvider
{
    /// <summary>Whether the current user may send <paramref name="request"/>.</summary>
    /// <typeparam name="TRequest">The type of the Request.</typeparam>
    /// <param name="request">The Request, so the answer can depend on its data.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>False to reject the Request with a <see cref="ForbiddenException"/>.</returns>
    Task<bool> IsAllowedAsync<TRequest>(TRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Checks for one Request whether the current user may send it with this data, such as whether the Order it names is
/// theirs. It runs after the <see cref="IAuthorizationProvider"/> allowed the Request and before validation, so it also gets
/// Requests that are invalid. AddDispatcher registers every class in the assembly that implements this interface; every
/// one of a Request must allow it. Inject <see cref="ICurrentUser"/> for the user.
/// </summary>
/// <typeparam name="TRequest">The Request it checks, or an interface or base class: it then checks every Request that has it.</typeparam>
public interface IRequestAuthorizer<in TRequest>
{
    /// <summary>Whether the current user may send <paramref name="request"/>.</summary>
    /// <param name="request">The Request to check.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>False to reject the Request with a <see cref="ForbiddenException"/>.</returns>
    Task<bool> IsAllowedAsync(TRequest request, CancellationToken cancellationToken);
}
