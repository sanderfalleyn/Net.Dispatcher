using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.RetryTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>A DbContext with a retrying execution strategy, as with EnableRetryOnFailure for SQL Server.</summary>
public sealed class EntityFrameworkCoreRetryTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_command_runs_in_its_transaction_with_a_retrying_strategy()
    {
        await using var app = CreateApp(out var attempts);
        var id = Guid.NewGuid();

        await app.Dispatcher.SendAsync(new SaveProbe.Command(id), CancellationToken);

        (await CountProbesAsync(app, id)).Should().Be(1);
        attempts.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_transient_failure_runs_the_command_again_and_saves_it_once()
    {
        await using var app = CreateApp(out var attempts);
        var id = Guid.NewGuid();

        await app.Dispatcher.SendAsync(new SaveProbe.Command(id, TransientFailures: 1), CancellationToken);

        (await CountProbesAsync(app, id)).Should().Be(1);
        attempts.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_command_that_keeps_failing_gives_up_after_the_retries_and_saves_nothing()
    {
        await using var app = CreateApp(out var attempts);
        var id = Guid.NewGuid();

        var send = () => app.Dispatcher.SendAsync(new SaveProbe.Command(id, TransientFailures: int.MaxValue), CancellationToken);

        await send.Should().ThrowAsync<RetryLimitExceededException>();
        (await CountProbesAsync(app, id)).Should().Be(0);
        attempts.Count.Should().Be(RetryingTestStrategy.MaxRetries + 1);
    }

    [Fact]
    public async Task A_failure_that_is_not_transient_is_not_retried()
    {
        await using var app = CreateApp(out var attempts);
        var id = Guid.NewGuid();

        var send = () => app.Dispatcher.SendAsync(new SaveProbe.Command(id, FailForGood: true), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("The Handler failed for good.");
        (await CountProbesAsync(app, id)).Should().Be(0);
        attempts.Count.Should().Be(1);
    }

    private static TestApp CreateApp(out Attempts attempts)
    {
        var handlerAttempts = new Attempts();
        attempts = handlerAttempts;
        return TestApp.Create(RetryTestFeatures.Types, (dispatcher, connectionString) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>();
            dispatcher.Services.AddSingleton(handlerAttempts);
            dispatcher.Services.ConfigureDbContext<TestDbContext>(options =>
                options.UseSqlite(connectionString, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryingTestStrategy(dependencies))));
        });
    }

    private static Task<int> CountProbesAsync(TestApp app, Guid id) =>
        app.QueryAsync(db => db.Probes.CountAsync(probe => probe.Id == id, CancellationToken));
}
