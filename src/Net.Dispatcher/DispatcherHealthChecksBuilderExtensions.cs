using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Net.Dispatcher.Events;

namespace Net.Dispatcher;

/// <summary>Adds the outbox of the Dispatcher's events to the health checks of the app.</summary>
public static class DispatcherHealthChecksBuilderExtensions
{
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Checks that the events of WithEvents are delivered: it reports <paramref name="failureStatus"/> when events are late,
    /// when the Dispatcher gave up on events, or when the outbox cannot be read within 10 seconds. Its data holds the
    /// numbers, never the contents of an event. See <see cref="IGivenUpEvents"/> to deliver or remove what was given up.
    /// </summary>
    /// <param name="builder">What <c>services.AddHealthChecks()</c> returned.</param>
    /// <param name="configure">Changes when the check fails.</param>
    /// <param name="name">The name of the check.</param>
    /// <param name="failureStatus">
    /// What a failed check reports; default Degraded, which a health endpoint answers with 200: the app still serves its
    /// users, and taking it out of a load balancer delivers no event.
    /// </param>
    /// <param name="tags">Tags to filter the checks of an endpoint by.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="ArgumentException">An option is out of range.</exception>
    public static IHealthChecksBuilder AddDispatcherOutbox(
        this IHealthChecksBuilder builder,
        Action<OutboxHealthOptions>? configure = null,
        string name = "dispatcher-outbox",
        HealthStatus failureStatus = HealthStatus.Degraded,
        IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var options = new OutboxHealthOptions();
        configure?.Invoke(options);
        if (options.MaxDelay < TimeSpan.Zero) throw new ArgumentException("MaxDelay cannot be negative.", nameof(configure));
        if (options.MaxGivenUp < 0) throw new ArgumentException("MaxGivenUp cannot be negative.", nameof(configure));

        return builder.Add(new HealthCheckRegistration(
            name,
            services => ActivatorUtilities.CreateInstance<OutboxHealthCheck>(services, options),
            failureStatus,
            tags,
            timeout));
    }
}

/// <summary>When the health check of the outbox fails: set them in AddDispatcherOutbox.</summary>
public sealed class OutboxHealthOptions
{
    /// <summary>
    /// How long an event may be late, on top of <see cref="EventOptions.PollingInterval"/>; default 1 minute. An event that
    /// waits for its next attempt after a failure is not late until that moment has passed.
    /// </summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>On how many deliveries the Dispatcher may have given up; default 0, so the first one fails the check.</summary>
    public int MaxGivenUp { get; set; }
}
