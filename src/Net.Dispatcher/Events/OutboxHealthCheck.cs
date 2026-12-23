using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Net.Dispatcher.Events;

/// <summary>
/// Whether the outbox is emptied in time, without events that were given up. The outbox is resolved while the check runs:
/// an exception then fails this check, not the whole health endpoint.
/// </summary>
internal sealed class OutboxHealthCheck(
    IServiceScopeFactory scopes,
    EventRegistry registry,
    EventOptions eventOptions,
    TimeProvider time,
    OutboxHealthOptions options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!registry.IsEnabled) throw new InvalidOperationException("The Dispatcher has no events to check: call WithEvents() on the builder that AddDispatcher returns.");

        OutboxStatus status;
        await using (var scope = scopes.CreateAsyncScope())
        {
            status = await scope.ServiceProvider.GetRequiredService<IOutbox>().GetStatusAsync(cancellationToken);
        }

        var late = status.NextAttemptAt is { } due && time.GetUtcNow().UtcDateTime - due is { Ticks: > 0 } passed ? passed : TimeSpan.Zero;
        var data = new Dictionary<string, object>
        {
            ["waiting"] = status.Waiting,
            ["late_seconds"] = late.TotalSeconds,
            ["given_up"] = status.GivenUp,
        };

        // Another instance's events are found at the next poll, so an event is not late before then.
        var problems = new List<string>();
        if (late > options.MaxDelay + eventOptions.PollingInterval)
        {
            problems.Add(FormattableString.Invariant($"An event has been due for {late.TotalSeconds:0} seconds."));
        }

        if (status.GivenUp > options.MaxGivenUp)
        {
            problems.Add(FormattableString.Invariant($"The Dispatcher gave up on {status.GivenUp} deliveries."));
        }

        return problems is []
            ? HealthCheckResult.Healthy("The events are delivered in time.", data)
            : new HealthCheckResult(context.Registration.FailureStatus, string.Join(' ', problems), data: data);
    }
}
