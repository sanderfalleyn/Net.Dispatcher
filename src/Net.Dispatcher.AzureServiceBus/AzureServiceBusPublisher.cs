using System.Diagnostics;
using System.Globalization;
using Azure.Messaging.ServiceBus;

namespace Net.Dispatcher;

/// <summary>
/// Sends an event to the topic, and returns once Azure Service Bus has it: the outbox removes it only then. The body is the
/// event as JSON, the subject its name; the user and the depth travel in application properties.
/// </summary>
internal sealed class AzureServiceBusPublisher(AzureServiceBusClients clients, AzureServiceBusEntities entities, AzureServiceBusOptions options, IEventReceiver receiver) : IEventPublisher, IAsyncDisposable
{
    private readonly Lazy<ServiceBusSender> sender = new(() => clients.Client.CreateSender(options.Topic));

    public async Task PublishAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var message = new ServiceBusMessage(envelope.Payload)
        {
            MessageId = envelope.EventId.ToString(),
            Subject = envelope.EventType,
            ContentType = "application/json",
        };
        message.ApplicationProperties[AzureServiceBusClients.DepthProperty] = envelope.Depth.ToString(CultureInfo.InvariantCulture);
        AddIfAny(message, AzureServiceBusClients.UserIdProperty, envelope.UserId);
        AddIfAny(message, AzureServiceBusClients.UserNameProperty, envelope.UserName);
        AddIfAny(message, AzureServiceBusClients.TraceParentProperty, envelope.TraceParent);

        // The Dispatcher's span of this publish, when the app records it.
        if (Activity.Current is { Kind: ActivityKind.Producer, Source.Name: DispatcherTelemetry.ActivitySourceName } publish)
        {
            AzureServiceBusTelemetry.Tag(publish, "publish", options, envelope);
        }

        await entities.EnsureAllAsync(receiver.Subscriptions, cancellationToken);
        await sender.Value.SendMessageAsync(message, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (sender.IsValueCreated)
        {
            await sender.Value.DisposeAsync();
        }
    }

    private static void AddIfAny(ServiceBusMessage message, string property, string? value)
    {
        if (value is not null)
        {
            message.ApplicationProperties[property] = value;
        }
    }
}
