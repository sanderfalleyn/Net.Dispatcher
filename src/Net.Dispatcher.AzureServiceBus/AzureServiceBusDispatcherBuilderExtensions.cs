using Azure.Core;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher;

/// <summary>Sends the events of the Dispatcher through Azure Service Bus.</summary>
public static class AzureServiceBusDispatcherBuilderExtensions
{
    /// <summary>
    /// Publishes every event from the outbox to a topic of Azure Service Bus, with the name of its type as subject, instead
    /// of delivering it to the app's handlers directly. Each <see cref="IEventHandler{TEvent}"/> of the app gets a
    /// subscription of its own on that topic: what arrives there goes into the outbox, and from there to the handler.
    /// Other apps on the same topic get the events too, and the app gets theirs. Call WithEvents first.
    /// </summary>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <param name="configure">
    /// Sets <see cref="AzureServiceBusOptions.ConnectionString"/>, or <see cref="AzureServiceBusOptions.FullyQualifiedNamespace"/>
    /// with <see cref="AzureServiceBusOptions.Credential"/>, and changes the other options.
    /// </param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="InvalidOperationException">WithEvents was not called first, or a publisher was chosen already.</exception>
    /// <exception cref="ArgumentException">The namespace is missing, or another option is out of range.</exception>
    public static DispatcherBuilder WithAzureServiceBus(this DispatcherBuilder builder, Action<AzureServiceBusOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AzureServiceBusOptions();
        configure(options);
        if (options.ConnectionString is null == options.FullyQualifiedNamespace is null) throw new ArgumentException("Set either the ConnectionString of Azure Service Bus, or its FullyQualifiedNamespace and a Credential.", nameof(configure));
        if (options is { FullyQualifiedNamespace: not null, Credential: null }) throw new ArgumentException("Set the Credential for the FullyQualifiedNamespace, such as new DefaultAzureCredential().", nameof(configure));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Topic, nameof(configure));
        if (options.MaxConcurrentCalls < 1) throw new ArgumentException("MaxConcurrentCalls must be at least 1.", nameof(configure));
        if (options.MaxDeliveryCount < 1) throw new ArgumentException("MaxDeliveryCount must be at least 1.", nameof(configure));
        if (options.RedeliveryDelay < TimeSpan.Zero) throw new ArgumentException("RedeliveryDelay cannot be negative.", nameof(configure));

        builder.WithEventPublisher<AzureServiceBusPublisher>();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<AzureServiceBusClients>();
        builder.Services.AddSingleton<AzureServiceBusEntities>();
        builder.Services.AddHostedService<AzureServiceBusConsumerService>();
        return builder;
    }
}

/// <summary>How the Dispatcher uses Azure Service Bus: set them in WithAzureServiceBus.</summary>
public sealed class AzureServiceBusOptions
{
    /// <summary>The connection string of the namespace, when the app does not sign in with a <see cref="Credential"/>.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>The namespace, such as <c>myapp.servicebus.windows.net</c>, with a <see cref="Credential"/>.</summary>
    public string? FullyQualifiedNamespace { get; set; }

    /// <summary>How the app signs in to <see cref="FullyQualifiedNamespace"/>, such as the <c>DefaultAzureCredential</c> of Azure.Identity.</summary>
    public TokenCredential? Credential { get; set; }

    /// <summary>
    /// The connection string to create the topic and the subscriptions with, when it differs from <see cref="ConnectionString"/>:
    /// the emulator has another port for it.
    /// </summary>
    public string? AdministrationConnectionString { get; set; }

    /// <summary>The topic of the events. Default net.dispatcher.events.</summary>
    public string Topic { get; set; } = "net.dispatcher.events";

    /// <summary>
    /// Goes before the name of each handler to name its subscription, such as "billing.". The instances of one app share the
    /// subscriptions, so each event reaches one of them; another app needs a prefix of its own. Default none.
    /// </summary>
    public string SubscriptionPrefix { get; set; } = "";

    /// <summary>
    /// Whether the app creates the topic, the subscriptions and their rules when they do not exist, which needs the Manage
    /// right, or the role Azure Service Bus Data Owner. Default true. When it is false, create them yourself, with the names
    /// of <see cref="SubscriptionOf"/> and a correlation rule on the subject for each event.
    /// </summary>
    public bool CreateEntities { get; set; } = true;

    /// <summary>How many events of one subscription the app stores at the same time; default 1.</summary>
    public int MaxConcurrentCalls { get; set; } = 1;

    /// <summary>How long to wait before an event that could not be stored goes back to its subscription; default 30 seconds.</summary>
    public TimeSpan RedeliveryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often a subscription that the app creates brings an event that could not be stored, before it goes to the
    /// dead-letter queue; default 1000, which takes hours. Azure's own default is 10, which is also the most that the
    /// emulator allows.
    /// </summary>
    public int MaxDeliveryCount { get; set; } = 1000;

    /// <summary>Changes how the app connects, such as <see cref="ServiceBusClientOptions.TransportType"/> for a network without AMQP.</summary>
    public Action<ServiceBusClientOptions>? ConfigureClient { get; set; }

    /// <summary>
    /// The name of the subscription of a handler: <see cref="SubscriptionPrefix"/> with the name of the handler. Azure allows
    /// 50 characters, so of a longer name the end is kept, with a hash of the whole name behind it.
    /// </summary>
    /// <param name="handler">The name of the handler: see <see cref="EventNames.Of"/>.</param>
    /// <returns>The name of its subscription.</returns>
    public string SubscriptionOf(string handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handler);
        return EntityName.Of(SubscriptionPrefix + handler);
    }
}
