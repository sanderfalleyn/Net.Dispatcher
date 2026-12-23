using System.Diagnostics;
using System.Globalization;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher;

/// <summary>
/// Gives each event handler of the app a subscription with a rule for the events it handles, and stores what arrives there in
/// the outbox through <see cref="IEventReceiver"/>; the event is completed once it is stored. The subscription of an old name
/// of a handler gets no new events, and what is left in it goes to the handler too. When the subscriptions cannot be set up
/// at the start, it tries again; after that the client recovers by itself.
/// </summary>
internal sealed class AzureServiceBusConsumerService(
    AzureServiceBusClients clients,
    AzureServiceBusEntities entities,
    AzureServiceBusOptions options,
    IEventReceiver receiver,
    ILogger<AzureServiceBusConsumerService> logger) : BackgroundService
{
    private static readonly TimeSpan retryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan timeToStore = TimeSpan.FromMinutes(5);
    private readonly List<ServiceBusProcessor> processors = [];

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await StopProcessorsAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (receiver.Subscriptions is []) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await entities.EnsureTopicAsync(stoppingToken);
                foreach (var subscription in receiver.Subscriptions)
                {
                    var name = options.SubscriptionOf(subscription.Handler);
                    await entities.EnsureSubscriptionAsync(name, subscription.Events, stoppingToken);
                    await StartAsync(name, subscription.Handler, stoppingToken);

                    // The handler's own subscription is there first: an event may then arrive in both, but not in neither.
                    foreach (var oldName in subscription.Aliases.Select(options.SubscriptionOf))
                    {
                        if (await entities.CloseOldSubscriptionAsync(oldName, stoppingToken))
                        {
                            if (options.CreateEntities)
                            {
                                AzureServiceBusLog.TakingInOldSubscription(logger, oldName, subscription.Handler);
                            }
                            else
                            {
                                AzureServiceBusLog.TakingInOpenSubscription(logger, oldName, subscription.Handler);
                            }

                            await StartAsync(oldName, subscription.Handler, stoppingToken);
                        }
                    }
                }

                return;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                AzureServiceBusLog.CannotConsume(logger, exception, retryDelay.TotalSeconds);
                await StopProcessorsAsync();
                await Task.Delay(retryDelay, stoppingToken);
            }
        }
    }

    private async Task StartAsync(string subscription, string handler, CancellationToken stoppingToken)
    {
        var processor = clients.Client.CreateProcessor(options.Topic, subscription, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            MaxConcurrentCalls = options.MaxConcurrentCalls,

            // An event that could not be stored is held during the delay.
            MaxAutoLockRenewalDuration = options.RedeliveryDelay + timeToStore,
        });
        processors.Add(processor);
        processor.ProcessMessageAsync += arrived => ReceiveAsync(arrived, handler);
        processor.ProcessErrorAsync += failed =>
        {
            AzureServiceBusLog.ReceiveFailed(logger, failed.Exception, subscription, failed.ErrorSource);
            return Task.CompletedTask;
        };
        await processor.StartProcessingAsync(stoppingToken);
    }

    // Disposing a processor stops it, and waits for the events it is storing.
    private async Task StopProcessorsAsync()
    {
        await Task.WhenAll(processors.Select(processor => processor.DisposeAsync().AsTask()));
        processors.Clear();
    }

    private async Task ReceiveAsync(ProcessMessageEventArgs arrived, string handler)
    {
        var stopping = arrived.CancellationToken;
        if (ToEnvelope(arrived.Message) is not { } envelope)
        {
            AzureServiceBusLog.Unreadable(logger, arrived.Message.MessageId, handler);
            await arrived.DeadLetterMessageAsync(arrived.Message, "NoEvent", "The message is not an event of Net.Dispatcher.", stopping);
            return;
        }

        // The parent is the Azure SDK's own span of this message when the app records it, otherwise the span that
        // published the event: never a span that happened to be current when the app started.
        var parent = Activity.Current is { } current && current.Source.Name.StartsWith(AzureServiceBusTelemetry.ClientSourcePrefix, StringComparison.Ordinal)
            ? default
            : AzureServiceBusTelemetry.ParentOf(envelope.TraceParent);
        using var activity = AzureServiceBusTelemetry.Source.StartActivity($"receive {envelope.EventType}", ActivityKind.Consumer, parent);
        AzureServiceBusTelemetry.Tag(activity, "receive", options, envelope);
        activity?.SetTag("dispatcher.event.handler", handler);

        try
        {
            // The handler's span joins this trace, as a child of this span when there is one.
            await receiver.ReceiveAsync(envelope with { TraceParent = activity?.Id ?? envelope.TraceParent }, handler, stopping);

            // It is stored: also when the app stops right now. Stopping the processor waits for this.
            await arrived.CompleteMessageAsync(arrived.Message, CancellationToken.None);
        }
        catch (Exception exception) when (!stopping.IsCancellationRequested)
        {
            AzureServiceBusTelemetry.Fail(activity, exception);
            AzureServiceBusLog.CannotStore(logger, exception, envelope.EventType, handler, options.RedeliveryDelay.TotalSeconds);
            await Task.Delay(options.RedeliveryDelay, stopping);
            await arrived.AbandonMessageAsync(arrived.Message, cancellationToken: stopping);
        }
    }

    private static EventEnvelope? ToEnvelope(ServiceBusReceivedMessage message)
    {
        if (!Guid.TryParse(message.MessageId, out var eventId) || message.Subject is not { Length: > 0 } eventType) return null;
        if (!int.TryParse(Text(message, AzureServiceBusClients.DepthProperty), NumberStyles.None, CultureInfo.InvariantCulture, out var depth)) return null;

        return new EventEnvelope(
            eventId,
            eventType,
            message.Body.ToString(),
            Text(message, AzureServiceBusClients.UserIdProperty),
            Text(message, AzureServiceBusClients.UserNameProperty),
            depth)
        {
            TraceParent = Text(message, AzureServiceBusClients.TraceParentProperty),
        };
    }

    private static string? Text(ServiceBusReceivedMessage message, string property) =>
        message.ApplicationProperties.TryGetValue(property, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
}

internal static partial class AzureServiceBusLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "The topic and subscriptions of Azure Service Bus cannot be set up; trying again in {DelaySeconds} seconds. Creating them needs the Manage right, or create them yourself and set CreateEntities to false")]
    public static partial void CannotConsume(ILogger logger, Exception exception, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Receiving from the subscription {Subscription} of Azure Service Bus failed at {ErrorSource}; the client goes on by itself")]
    public static partial void ReceiveFailed(ILogger logger, Exception exception, string subscription, ServiceBusErrorSource errorSource);

    [LoggerMessage(Level = LogLevel.Error, Message = "The message {MessageId} for {Handler} is not an event of Net.Dispatcher; it went to the dead-letter queue")]
    public static partial void Unreadable(ILogger logger, string messageId, string handler);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Event} for {Handler} could not be stored in the outbox; it goes back to its subscription in {DelaySeconds} seconds")]
    public static partial void CannotStore(ILogger logger, Exception exception, string @event, string handler, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The subscription {Subscription} has an old name of {Handler}, and what arrives in it goes to that handler. CreateEntities is false, so remove its rules yourself: until then, new events arrive in both subscriptions. Delete it once it is empty, and remove the alias")]
    public static partial void TakingInOpenSubscription(ILogger logger, string subscription, string handler);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The subscription {Subscription} has an old name of {Handler}: it gets no new events, and what is left in it goes to that handler. Delete the subscription once it is empty, and remove the alias")]
    public static partial void TakingInOldSubscription(ILogger logger, string subscription, string handler);
}
