using Microsoft.AspNetCore.Authorization;

namespace Net.Dispatcher.Tests;

/// <summary>Requests for the endpoints; most Handlers give back what arrived.</summary>
public static class EndpointTestFeatures
{
    public enum Color
    {
        Red,
        Blue,
    }

    public static class GetItem
    {
        [AllowAnonymous]
        public sealed record Request(Guid Id, string? Filter) : IRequest<Response>;

        public sealed record Response(Guid Id, string? Filter);

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult(new Response(request.Id, request.Filter));
        }
    }

    public static class AddItem
    {
        [AllowAnonymous]
        public sealed record Command(string Title, int Quantity) : ICommand<Response>;

        public sealed record Response(string Title, int Quantity, int Run);

        public sealed class Validator : IRequestValidator<Command>
        {
            public Task<IReadOnlyList<ValidationError>> ValidateAsync(Command request, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<ValidationError>>(string.IsNullOrEmpty(request.Title) ? [new ValidationError("Title", "Title is required.")] : []);
        }

        public sealed class Handler(Counter counter) : ICommandHandler<Command, Response>
        {
            public Task<Response> HandleAsync(Command command, CancellationToken cancellationToken) => Task.FromResult(new Response(command.Title, command.Quantity, ++counter.Count));
        }
    }

    public static class RenameItem
    {
        [AllowAnonymous]
        public sealed record Command(Guid Id, string Title) : ICommand<Command>;

        public sealed class Handler : ICommandHandler<Command, Command>
        {
            public Task<Command> HandleAsync(Command command, CancellationToken cancellationToken) => Task.FromResult(command);
        }
    }

    public static class MoveItem
    {
        [AllowAnonymous]
        public sealed record Command : ICommand
        {
            public int Position { get; init; }

            public Color? Color { get; init; }

            public DateTime At { get; init; }
        }

        public sealed class Handler(Counter counter) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                counter.Moved = command;
                return Task.CompletedTask;
            }
        }
    }

    public static class RemoveItem
    {
        [AllowAnonymous]
        public sealed record Command(Guid Id) : ICommand;

        public sealed class Handler : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken) =>
                command.Id == Guid.Empty ? throw new NotFoundException("Item", command.Id) : Task.CompletedTask;
        }
    }

    public static class GetOwnItem
    {
        [Authorize]
        public sealed record Request(string Owner) : IRequest<string>;

        public sealed class OwnerOnly(ICurrentUser user) : IRequestAuthorizer<Request>
        {
            public Task<bool> IsAllowedAsync(Request request, CancellationToken cancellationToken) => Task.FromResult(user.Id == request.Owner);
        }

        public sealed class Handler : IRequestHandler<Request, string>
        {
            public Task<string> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult($"the item of {request.Owner}");
        }
    }

    public sealed class Counter
    {
        public int Count { get; set; }

        public MoveItem.Command? Moved { get; set; }
    }
}
