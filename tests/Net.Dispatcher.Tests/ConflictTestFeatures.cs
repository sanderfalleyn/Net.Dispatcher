using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Net.Dispatcher.Tests.TestInfrastructure;
using NHibernate;

namespace Net.Dispatcher.Tests;

/// <summary>Commands that change a row while someone else changes it too: after the Handler read it, and before it is saved.</summary>
public static class ConflictTestFeatures
{
    public const string ChangeItElsewhere = "UPDATE Versioned SET Version = Version + 1";

    public static class OnEntityFrameworkCore
    {
        [AllowAnonymous]
        public sealed record Command : ICommand;

        public sealed class Handler(TestDbContext db) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                var row = await db.Versioned.SingleAsync(cancellationToken);
                await db.Database.ExecuteSqlRawAsync(ChangeItElsewhere, cancellationToken);
                row.Name = "changed";
            }
        }
    }

    public static class OnNHibernate
    {
        [AllowAnonymous]
        public sealed record Command : ICommand;

        public sealed class Handler(ISession session) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                var row = await session.GetAsync<VersionedRow>("a", cancellationToken);
                await session.CreateSQLQuery(ChangeItElsewhere).ExecuteUpdateAsync(cancellationToken);
                row.Name = "changed";
            }
        }
    }
}
