using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher.Tests.TestInfrastructure;

namespace Net.Dispatcher.Tests;

/// <summary>Features for an app whose DbContext retries transient failures.</summary>
public static class RetryTestFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(RetryTestFeatures));

    /// <summary>Saves a Probe itself, then fails: with a transient failure as often as the Command says, or for good.</summary>
    public static class SaveProbe
    {
        [AllowAnonymous]
        public sealed record Command(Guid Id, int TransientFailures = 0, bool FailForGood = false) : ICommand;

        public sealed class Handler(TestDbContext db, Attempts attempts) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                attempts.Count++;
                db.Probes.Add(new Probe(command.Id));
                await db.SaveChangesAsync(cancellationToken);

                if (command.FailForGood) throw new InvalidOperationException("The Handler failed for good.");
                if (attempts.Count <= command.TransientFailures) throw new TransientTestException();
            }
        }
    }
}
