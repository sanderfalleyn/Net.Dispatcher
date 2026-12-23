using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>Cached Requests, and a Command that forgets them; <see cref="Runs"/> counts how often their Handlers ran.</summary>
public static class CachingTestFeatures
{
    public sealed class Runs
    {
        private int count;

        public int Count => count;

        /// <summary>What a Handler waits for before it answers; it gets the number of its run.</summary>
        public Func<int, CancellationToken, Task> Wait { get; set; } = (_, _) => Task.CompletedTask;

        public async Task<Response> NextAsync(string? user, CancellationToken cancellationToken)
        {
            var run = Interlocked.Increment(ref count);
            await Wait(run, cancellationToken);
            return new Response(run, user);
        }
    }

    public sealed record Response(int Run, string? User);

    public static class GetPersonal
    {
        [AllowAnonymous]
        public sealed record Request(string Filter, int Milliseconds = 60_000) : IRequest<Response>, ICachedRequest
        {
            TimeSpan ICachedRequest.CacheFor => TimeSpan.FromMilliseconds(Milliseconds);

            IEnumerable<string> ICachedRequest.CacheTags => ["all", $"filter:{Filter}"];
        }

        public sealed class Handler(Runs runs, ICurrentUser user) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) => runs.NextAsync(user.Id, cancellationToken);
        }
    }

    public static class GetShared
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>, ICachedRequest
        {
            TimeSpan ICachedRequest.CacheFor => TimeSpan.FromMinutes(1);

            bool ICachedRequest.IsSameForEveryUser => true;
        }

        public sealed class Handler(Runs runs) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) => runs.NextAsync(user: null, cancellationToken);
        }
    }

    public static class GetForAdmins
    {
        [Authorize(Roles = Users.AdminRole)]
        public sealed record Request : IRequest<Response>, ICachedRequest
        {
            TimeSpan ICachedRequest.CacheFor => TimeSpan.FromMinutes(1);
        }

        public sealed class Handler(Runs runs, ICurrentUser user) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) => runs.NextAsync(user.Id, cancellationToken);
        }
    }

    public static class Change
    {
        [AllowAnonymous]
        public sealed record Command(string Tag, bool Fail = false) : ICommand;

        public sealed class Handler(ICachedResponses responses) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                responses.Forget(command.Tag);
                return command.Fail ? throw new InvalidOperationException("The change failed.") : Task.CompletedTask;
            }
        }
    }
}

/// <summary>An event whose handler forgets a tag.</summary>
public static class CachingEventTestFeatures
{
    public sealed record Changed(string Tag) : IEvent;

    public static class Announce
    {
        [AllowAnonymous]
        public sealed record Command(string Tag) : ICommand;

        public sealed class Handler(IEvents events) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                events.Raise(new Changed(command.Tag));
                return Task.CompletedTask;
            }
        }
    }

    public sealed class ChangedHandler(ICachedResponses responses) : IEventHandler<Changed>
    {
        public Task HandleAsync(Changed @event, CancellationToken cancellationToken)
        {
            responses.Forget(@event.Tag);
            return Task.CompletedTask;
        }
    }
}

/// <summary>A Command that wants its Response cached, which makes no sense.</summary>
public static class CachedCommandTestFeatures
{
    [AllowAnonymous]
    public sealed record Command : ICommand, ICachedRequest
    {
        public TimeSpan CacheFor => TimeSpan.FromMinutes(1);
    }

    public sealed class Handler : ICommandHandler<Command>
    {
        public Task HandleAsync(Command command, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
