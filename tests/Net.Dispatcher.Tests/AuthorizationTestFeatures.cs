using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>Features whose authorization depends on the data of the Request, with the [Authorize] attributes.</summary>
public static class AuthorizationTestFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(AuthorizationTestFeatures));

    /// <summary>A signed-in user may read only the Notes they own: its Authorizer compares the Request with the user.</summary>
    public static class ReadOwnNote
    {
        [Authorize]
        public sealed record Request(string OwnerId, string Text) : IRequest<Response>;

        public sealed record Response(string Text);

        public sealed class Validator : AbstractValidator<Request>
        {
            public Validator() => RuleFor(request => request.Text).NotEmpty();
        }

        public sealed class Authorizer(ICurrentUser user) : IRequestAuthorizer<Request>
        {
            public Task<bool> IsAllowedAsync(Request request, CancellationToken cancellationToken)
            {
                // [Authorize] lets only a signed-in user through, so this never runs for an anonymous one.
                var userId = user.Id ?? throw new InvalidOperationException("The Authorizer ran for an anonymous user.");
                return Task.FromResult(request.OwnerId == userId);
            }
        }

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(request.Text));
        }
    }

    /// <summary>Its policy has an ASP.NET Core handler that gets the Request as its resource.</summary>
    public static class ReadNoteByPolicy
    {
        public const string Policy = "NoteOwner";

        [Authorize(Policy = Policy)]
        public sealed record Request(string OwnerId) : IRequest<Response>;

        public sealed record Response(string OwnerId);

        public sealed class OwnerRequirement : IAuthorizationRequirement;

        public sealed class OwnerHandler : AuthorizationHandler<OwnerRequirement, Request>
        {
            protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, OwnerRequirement requirement, Request resource)
            {
                if (resource.OwnerId == context.User.FindFirstValue(ClaimTypes.NameIdentifier))
                {
                    context.Succeed(requirement);
                }

                return Task.CompletedTask;
            }
        }

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(request.OwnerId));
        }
    }
}

/// <summary>Features of an app that authorizes with a provider of its own: none of them has [AllowAnonymous].</summary>
public static class OwnProviderFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(OwnProviderFeatures));

    /// <summary>A Request that names the user it belongs to.</summary>
    public interface IOwned
    {
        string OwnerId { get; }
    }

    /// <summary>Lets a user send only the Requests that name them.</summary>
    public sealed class OwnerAuthorization(ICurrentUser user) : IAuthorizationProvider
    {
        public Task<bool> IsAllowedAsync<TRequest>(TRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(request is IOwned owned && owned.OwnerId == user.Id);
    }

    /// <summary>Has no authorization attribute at all.</summary>
    public static class ReadNote
    {
        public sealed record Request(string OwnerId) : IRequest<Response>, IOwned;

        public sealed record Response(string OwnerId);

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(request.OwnerId));
        }
    }

    /// <summary>Has [Authorize] with the Admin policy, which the provider does not look at.</summary>
    public static class ReadAsAdmin
    {
        [Authorize(Policy = Users.AdminPolicy)]
        public sealed record Request(string OwnerId) : IRequest<Response>, IOwned;

        public sealed record Response(string OwnerId);

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(request.OwnerId));
        }
    }

    /// <summary>A locked Note stays as it is, also for its owner: its Authorizer runs after the provider.</summary>
    public static class EditNote
    {
        public sealed record Command(string OwnerId, bool Locked) : ICommand, IOwned;

        public sealed class Authorizer : IRequestAuthorizer<Command>
        {
            public Task<bool> IsAllowedAsync(Command command, CancellationToken cancellationToken) =>
                Task.FromResult(!command.Locked);
        }

        public sealed class Handler : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
