using Microsoft.EntityFrameworkCore.Storage;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>
/// A retrying execution strategy, as SQL Server's with EnableRetryOnFailure, that sees only a
/// <see cref="TransientTestException"/> as transient.
/// </summary>
public sealed class RetryingTestStrategy(ExecutionStrategyDependencies dependencies)
    : ExecutionStrategy(dependencies, MaxRetries, TimeSpan.Zero)
{
    public const int MaxRetries = 2;

    protected override bool ShouldRetryOn(Exception exception) => exception is TransientTestException;
}

/// <summary>A failure that goes away when you try again, such as a dropped connection.</summary>
public sealed class TransientTestException() : Exception("A transient failure.");

/// <summary>How often a Handler ran, in one test app.</summary>
public sealed class Attempts
{
    public int Count { get; set; }
}
