using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher;

/// <summary>The one connection of the app to Azure Service Bus, opened when it is first used. The client recovers it after a failure.</summary>
internal sealed class AzureServiceBusClients : IAsyncDisposable
{
    public const string UserIdProperty = "net-dispatcher-user-id";
    public const string UserNameProperty = "net-dispatcher-user-name";
    public const string DepthProperty = "net-dispatcher-depth";
    public const string TraceParentProperty = "traceparent";

    private readonly Lazy<ServiceBusClient> client;
    private readonly Lazy<ServiceBusAdministrationClient> administration;

    [ActivatorUtilitiesConstructor]
    public AzureServiceBusClients(AzureServiceBusOptions options)
        : this(() => CreateClient(options), () => CreateAdministration(options))
    {
    }

    /// <summary>For the tests, which bring clients without Azure.</summary>
    internal AzureServiceBusClients(Func<ServiceBusClient> createClient, Func<ServiceBusAdministrationClient> createAdministration)
    {
        client = new Lazy<ServiceBusClient>(createClient);
        administration = new Lazy<ServiceBusAdministrationClient>(createAdministration);
    }

    public ServiceBusClient Client => client.Value;

    public ServiceBusAdministrationClient Administration => administration.Value;

    public async ValueTask DisposeAsync()
    {
        if (client.IsValueCreated)
        {
            await client.Value.DisposeAsync();
        }
    }

    private static ServiceBusClient CreateClient(AzureServiceBusOptions options)
    {
        var clientOptions = new ServiceBusClientOptions { Identifier = "Net.Dispatcher" };
        options.ConfigureClient?.Invoke(clientOptions);
        return options.ConnectionString is { } connectionString
            ? new ServiceBusClient(connectionString, clientOptions)
            : new ServiceBusClient(options.FullyQualifiedNamespace, options.Credential, clientOptions);
    }

    private static ServiceBusAdministrationClient CreateAdministration(AzureServiceBusOptions options) =>
        (options.AdministrationConnectionString ?? options.ConnectionString) is { } connectionString
            ? new ServiceBusAdministrationClient(connectionString)
            : new ServiceBusAdministrationClient(options.FullyQualifiedNamespace, options.Credential);
}
