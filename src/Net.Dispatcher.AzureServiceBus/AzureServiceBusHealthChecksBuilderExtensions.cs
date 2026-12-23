using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Net.Dispatcher;

/// <summary>Adds the Azure Service Bus of the Dispatcher's events to the health checks of the app.</summary>
public static class AzureServiceBusHealthChecksBuilderExtensions
{
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Checks that Azure Service Bus answers on the connection of WithAzureServiceBus, and that the app may send to its topic:
    /// it reports <paramref name="failureStatus"/> when it does not within 10 seconds.
    /// </summary>
    /// <param name="builder">What <c>services.AddHealthChecks()</c> returned.</param>
    /// <param name="name">The name of the check.</param>
    /// <param name="failureStatus">
    /// What a failed check reports; default Degraded, which a health endpoint answers with 200: without Azure Service Bus the
    /// app still serves its users, and the events wait in the outbox.
    /// </param>
    /// <param name="tags">Tags to filter the checks of an endpoint by.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static IHealthChecksBuilder AddDispatcherAzureServiceBus(
        this IHealthChecksBuilder builder,
        string name = "dispatcher-azure-service-bus",
        HealthStatus failureStatus = HealthStatus.Degraded,
        IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return builder.Add(new HealthCheckRegistration(name, services => new AzureServiceBusHealthCheck(services), failureStatus, tags, timeout));
    }
}

/// <summary>
/// Whether Azure Service Bus answers: opens a new link to the topic on the app's own connection, which starting a batch does,
/// and sends nothing. An exception, such as a missing right, fails the check with its message.
/// </summary>
internal sealed class AzureServiceBusHealthCheck(IServiceProvider services) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var clients = services.GetService<AzureServiceBusClients>() ?? throw new InvalidOperationException("The Dispatcher does not use Azure Service Bus: call WithAzureServiceBus() on the builder that AddDispatcher returns.");

        await services.GetRequiredService<AzureServiceBusEntities>().EnsureTopicAsync(cancellationToken);
        await using var sender = clients.Client.CreateSender(services.GetRequiredService<AzureServiceBusOptions>().Topic);
        using var batch = await sender.CreateMessageBatchAsync(cancellationToken);
        return HealthCheckResult.Healthy("Azure Service Bus answers.");
    }
}
