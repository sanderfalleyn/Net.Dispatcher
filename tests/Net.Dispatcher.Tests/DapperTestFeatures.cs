using System.Data;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>Features whose Handlers use Dapper on the <see cref="DbSession"/> of their Request.</summary>
public static class DapperTestFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(DapperTestFeatures));

    public static class InsertNote
    {
        [AllowAnonymous]
        public sealed record Command(string Id, bool FailAfterInsert = false) : ICommand;

        public sealed class Handler(DbSession session) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                await session.Connection.ExecuteAsync(new CommandDefinition("INSERT INTO Notes (Id) VALUES (@Id)", new { command.Id }, session.Transaction, cancellationToken: cancellationToken));
                if (command.FailAfterInsert) throw new InvalidOperationException("The Handler failed after its insert.");
            }
        }
    }

    /// <summary>Tells whether the connection is open and a transaction runs, in a reading Request and in a Command.</summary>
    public static class Connection
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        [AllowAnonymous]
        public sealed record Command : ICommand<Response>;

        public sealed record Response(bool IsOpen, bool InTransaction);

        public sealed class Handler(DbSession session) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(session.Connection.State is ConnectionState.Open, session.Transaction is not null));
        }

        public sealed class CommandHandler(DbSession session) : ICommandHandler<Command, Response>
        {
            public Task<Response> HandleAsync(Command command, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(session.Connection.State is ConnectionState.Open, session.Transaction is not null));
        }
    }
}
