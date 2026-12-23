using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>Commands with an idempotency key; <see cref="Runs"/> counts how often their Handlers ran.</summary>
public static class IdempotencyTestFeatures
{
    public sealed class Runs
    {
        public int Count { get; set; }
    }

    public sealed record Receipt(int Number, string Note);

    public static class Pay
    {
        [AllowAnonymous]
        public sealed record Command(string Note, string? Key, bool Fail = false) : ICommand<Receipt>, IIdempotentCommand
        {
            string? IIdempotentCommand.IdempotencyKey => Key;
        }

        public sealed class Handler(INoteWriter notes, Runs runs) : ICommandHandler<Command, Receipt>
        {
            public async Task<Receipt> HandleAsync(Command command, CancellationToken cancellationToken)
            {
                runs.Count++;
                await notes.AddAsync($"{command.Note}-{runs.Count}", cancellationToken);
                if (command.Fail && runs.Count is 1) throw new InvalidOperationException("The first payment failed.");

                return new Receipt(runs.Count, command.Note);
            }
        }
    }

    public static class Confirm
    {
        [AllowAnonymous]
        public sealed record Command(string Key) : ICommand, IIdempotentCommand
        {
            string? IIdempotentCommand.IdempotencyKey => Key;
        }

        public sealed class Handler(Runs runs) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                runs.Count++;
                return Task.CompletedTask;
            }
        }
    }

    public static class Refund
    {
        [Authorize(Roles = Users.AdminRole)]
        public sealed record Command(string Key) : ICommand<int>, IIdempotentCommand
        {
            string? IIdempotentCommand.IdempotencyKey => Key;
        }

        public sealed class Handler(Runs runs) : ICommandHandler<Command, int>
        {
            public Task<int> HandleAsync(Command command, CancellationToken cancellationToken) => Task.FromResult(++runs.Count);
        }
    }
}

/// <summary>A Request that only reads, with a key it has no use for.</summary>
public static class IdempotentReadTestFeatures
{
    [AllowAnonymous]
    public sealed record Request : IRequest<int>, IIdempotentCommand
    {
        public string? IdempotencyKey => null;
    }

    public sealed class Handler : IRequestHandler<Request, int>
    {
        public Task<int> HandleAsync(Request request, CancellationToken cancellationToken) => Task.FromResult(1);
    }
}
