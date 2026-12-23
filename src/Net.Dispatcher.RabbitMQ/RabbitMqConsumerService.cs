using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Net.Dispatcher;

/// <summary>
/// Gives each event handler of the app a durable queue, bound to the events it handles, and stores what arrives there in
/// the outbox through <see cref="IEventReceiver"/>; the event is acknowledged once it is stored. The queue of an old name
/// of a handler is unbound, and what is left in it goes to the handler too. When RabbitMQ cannot be reached at the start,
/// it tries again; after that RabbitMQ.Client recovers the connection and the consumers.
/// </summary>
internal sealed class RabbitMqConsumerService(
    RabbitMqConnection connection,
    RabbitMqOptions options,
    IEventReceiver receiver,
    ILogger<RabbitMqConsumerService> logger) : BackgroundService
{
    private const ushort NotFound = 404;
    private static readonly TimeSpan reconnectDelay = TimeSpan.FromSeconds(5);
    private readonly List<IChannel> channels = [];
    private readonly ConcurrentDictionary<Task, bool> receiving = new();

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        // An event that is being stored is acknowledged first: otherwise RabbitMQ brings it again after a restart.
        await Task.WhenAll(receiving.Keys).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var channel in channels)
        {
            await channel.DisposeAsync();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (receiver.Subscriptions is []) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var subscription in receiver.Subscriptions)
                {
                    channels.Add(await ConsumeAsync(subscription, stoppingToken));
                    foreach (var alias in subscription.Aliases)
                    {
                        if (await ConsumeOldQueueAsync(subscription, alias, stoppingToken) is { } oldQueue)
                        {
                            channels.Add(oldQueue);
                        }
                    }
                }

                return;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                RabbitMqLog.CannotConsume(logger, exception, reconnectDelay.TotalSeconds);
                foreach (var channel in channels)
                {
                    await channel.DisposeAsync();
                }

                channels.Clear();
                await Task.Delay(reconnectDelay, stoppingToken);
            }
        }
    }

    private async Task<IChannel> ConsumeAsync(EventSubscription subscription, CancellationToken stoppingToken)
    {
        var channel = await connection.OpenChannelAsync(confirmPublishing: false, stoppingToken);
        var queue = options.QueuePrefix + subscription.Handler;
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, new Dictionary<string, object?>(options.QueueArguments), cancellationToken: stoppingToken);
        foreach (var eventName in subscription.Events)
        {
            await channel.QueueBindAsync(queue, options.Exchange, eventName, cancellationToken: stoppingToken);
        }

        await StartConsumingAsync(channel, queue, subscription.Handler, stoppingToken);
        return channel;
    }

    // The handler's own queue is bound first: an event may then arrive in both queues, but none in neither.
    private async Task<IChannel?> ConsumeOldQueueAsync(EventSubscription subscription, string alias, CancellationToken stoppingToken)
    {
        var queue = options.QueuePrefix + alias;
        if (!await QueueExistsAsync(queue, stoppingToken)) return null;

        var channel = await connection.OpenChannelAsync(confirmPublishing: false, stoppingToken);
        foreach (var eventName in subscription.Events)
        {
            await channel.QueueUnbindAsync(queue, options.Exchange, eventName, cancellationToken: stoppingToken);
        }

        RabbitMqLog.TakingInOldQueue(logger, queue, subscription.Handler);
        await StartConsumingAsync(channel, queue, subscription.Handler, stoppingToken);
        return channel;
    }

    private async Task StartConsumingAsync(IChannel channel, string queue, string handler, CancellationToken stoppingToken)
    {
        await channel.BasicQosAsync(prefetchSize: 0, options.PrefetchCount, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            var receive = ReceiveAsync(channel, handler, delivery, stoppingToken);
            receiving.TryAdd(receive, true);
            try
            {
                await receive;
            }
            finally
            {
                receiving.TryRemove(receive, out var _);
            }
        };
        await channel.BasicConsumeAsync(queue, autoAck: false, consumer, stoppingToken);
    }

    // A passive declare of a queue that does not exist closes its channel: this one serves only for that.
    private async Task<bool> QueueExistsAsync(string queue, CancellationToken stoppingToken)
    {
        await using var probe = await connection.OpenChannelAsync(confirmPublishing: false, stoppingToken);
        try
        {
            await probe.QueueDeclarePassiveAsync(queue, stoppingToken);
            return true;
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason is { ReplyCode: NotFound })
        {
            return false;
        }
    }

    private async Task ReceiveAsync(IChannel channel, string handler, BasicDeliverEventArgs delivery, CancellationToken stoppingToken)
    {
        if (ToEnvelope(delivery) is not { } envelope)
        {
            // It would come back forever: RabbitMQ drops it, or moves it to the dead-letter exchange of the queue.
            RabbitMqLog.Unreadable(logger, delivery.RoutingKey, handler);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, stoppingToken);
            return;
        }

        // The parent is RabbitMQ.Client's own span of this delivery when the app records it, otherwise the span that
        // published the event: never a span that happened to be current when the app started.
        var parent = Activity.Current is { Source.Name: RabbitMqTelemetry.ClientSubscriberSourceName } ? default : RabbitMqTelemetry.ParentOf(envelope.TraceParent);
        using var activity = RabbitMqTelemetry.Source.StartActivity($"receive {envelope.EventType}", ActivityKind.Consumer, parent);
        RabbitMqTelemetry.Tag(activity, "receive", options, envelope);
        activity?.SetTag("dispatcher.event.handler", handler);

        try
        {
            // The handler's span joins this trace, as a child of this span when there is one.
            await receiver.ReceiveAsync(envelope with { TraceParent = activity?.Id ?? envelope.TraceParent }, handler, stoppingToken);

            // It is stored: also when the app stops right now.
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            RabbitMqTelemetry.Fail(activity, exception);
            RabbitMqLog.CannotStore(logger, exception, envelope.EventType, handler, options.RedeliveryDelay.TotalSeconds);
            await Task.Delay(options.RedeliveryDelay, stoppingToken);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, stoppingToken);
        }
    }

    private static EventEnvelope? ToEnvelope(BasicDeliverEventArgs delivery)
    {
        var properties = delivery.BasicProperties;
        if (!Guid.TryParse(properties.MessageId, out var eventId)) return null;
        if (!int.TryParse(RabbitMqConnection.Text(properties.Headers, RabbitMqConnection.DepthHeader), NumberStyles.None, CultureInfo.InvariantCulture, out var depth)) return null;

        return new EventEnvelope(
            eventId,
            properties.Type ?? delivery.RoutingKey,
            Encoding.UTF8.GetString(delivery.Body.Span),
            RabbitMqConnection.Text(properties.Headers, RabbitMqConnection.UserIdHeader),
            RabbitMqConnection.Text(properties.Headers, RabbitMqConnection.UserNameHeader),
            depth)
        {
            TraceParent = RabbitMqConnection.Text(properties.Headers, RabbitMqConnection.TraceParentHeader),
        };
    }
}

internal static partial class RabbitMqLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "RabbitMQ cannot be reached to consume the events; trying again in {DelaySeconds} seconds")]
    public static partial void CannotConsume(ILogger logger, Exception exception, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "A message with routing key {RoutingKey} for {Handler} is not an event of Net.Dispatcher; it was rejected")]
    public static partial void Unreadable(ILogger logger, string routingKey, string handler);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Event} for {Handler} could not be stored in the outbox; it goes back to its queue in {DelaySeconds} seconds")]
    public static partial void CannotStore(ILogger logger, Exception exception, string @event, string handler, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The queue {Queue} has an old name of {Handler}: it is unbound, and what is left in it goes to that handler. Delete the queue once it is empty, and remove the alias")]
    public static partial void TakingInOldQueue(ILogger logger, string queue, string handler);
}
