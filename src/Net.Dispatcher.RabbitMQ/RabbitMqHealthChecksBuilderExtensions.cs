using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Net.Dispatcher;

/// <summary>Adds the RabbitMQ of the Dispatcher's events to the health checks of the app.</summary>
public static class RabbitMqHealthChecksBuilderExtensions
{
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Checks that RabbitMQ answers on the connection of WithRabbitMq, and that the exchange of the events is there: it
    /// reports <paramref name="failureStatus"/> when it does not within 10 seconds.
    /// </summary>
    /// <param name="builder">What <c>services.AddHealthChecks()</c> returned.</param>
    /// <param name="name">The name of the check.</param>
    /// <param name="failureStatus">
    /// What a failed check reports; default Degraded, which a health endpoint answers with 200: without RabbitMQ the app
    /// still serves its users, and the events wait in the outbox.
    /// </param>
    /// <param name="tags">Tags to filter the checks of an endpoint by.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static IHealthChecksBuilder AddDispatcherRabbitMq(
        this IHealthChecksBuilder builder,
        string name = "dispatcher-rabbitmq",
        HealthStatus failureStatus = HealthStatus.Degraded,
        IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return builder.Add(new HealthCheckRegistration(name, services => new RabbitMqHealthCheck(services), failureStatus, tags, timeout));
    }
}

/// <summary>
/// Whether RabbitMQ answers: opens a channel on the app's own connection, which also declares the exchange, and closes it.
/// An exception, such as a refused connection, fails the check with its message.
/// </summary>
internal sealed class RabbitMqHealthCheck(IServiceProvider services) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var connection = services.GetService<RabbitMqConnection>() ?? throw new InvalidOperationException("The Dispatcher does not use RabbitMQ: call WithRabbitMq() on the builder that AddDispatcher returns.");

        await using var channel = await connection.OpenChannelAsync(confirmPublishing: false, cancellationToken);
        return HealthCheckResult.Healthy("RabbitMQ answers.");
    }
}
