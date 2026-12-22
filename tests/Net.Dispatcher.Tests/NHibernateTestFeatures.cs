using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;
using NHibernate;

namespace Net.Dispatcher.Tests;

/// <summary>Features whose Handlers use the NHibernate <see cref="ISession"/> of their scope.</summary>
public static class NHibernateTestFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(NHibernateTestFeatures));

    public static class AddNote
    {
        public enum Failure
        {
            None,
            BeforeFlush,
            AfterFlush,
        }

        [AllowAnonymous]
        public sealed record Command(string Id, Failure Fail = Failure.None) : ICommand;

        public sealed class Handler(ISession session) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                await session.SaveAsync(new NoteRow { Id = command.Id }, cancellationToken);
                if (command.Fail is Failure.BeforeFlush) throw new InvalidOperationException("The Handler failed before a flush.");

                if (command.Fail is Failure.AfterFlush)
                {
                    await session.FlushAsync(cancellationToken);
                    throw new InvalidOperationException("The Handler failed after a flush.");
                }
            }
        }
    }

    public static class FlushModeOf
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        [AllowAnonymous]
        public sealed record Command : ICommand<Response>;

        public sealed record Response(FlushMode Mode);

        public sealed class Handler(ISession session) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(session.FlushMode));
        }

        public sealed class CommandHandler(ISession session) : ICommandHandler<Command, Response>
        {
            public Task<Response> HandleAsync(Command command, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(session.FlushMode));
        }
    }
}
