using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Net.Dispatcher;

/// <summary>
/// Consumes the durable queue of each event handler of the app, and stores what arrives there in the outbox through
/// <see cref="IEventReceiver"/>; the event is acknowledged once it is stored. The queue of an old name of a handler gets no
/// new events, and what is left in it goes to the handler too. Each queue is set up on its own, and again whenever RabbitMQ
/// ends its consumer, such as after a lost connection or when someone deletes the queue.
/// </summary>
internal sealed class RabbitMqConsumerService(
    RabbitMqConnection connection,
    RabbitMqTopology topology,
    RabbitMqOptions options,
    IEventReceiver receiver,
    ILogger<RabbitMqConsumerService> logger) : BackgroundService
{
    private static readonly TimeSpan reconnectDelay = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<(string Handler, string Event), bool> notHandled = new();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(receiver.Subscriptions.Select(subscription => ConsumeAsync(subscription, stoppingToken)));

    private async Task ConsumeAsync(EventSubscription subscription, CancellationToken stoppingToken)
    {
        // The handler's own queue is bound first: an event may then arrive in both queues, but none in neither.
        var isBound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var own = KeepConsumingAsync(topology.QueueOf(subscription.Handler), subscription, async _ =>
        {
            await topology.EnsureQueueAsync(subscription, stoppingToken);
            isBound.TrySetResult();
            return true;
        }, stoppingToken);
        var old = subscription.Aliases.Select(topology.QueueOf).Select(async queue =>
        {
            await isBound.Task.WaitAsync(stoppingToken);
            await KeepConsumingAsync(queue, subscription, name => topology.CloseOldQueueAsync(name, subscription, stoppingToken), stoppingToken);
        });
        await Task.WhenAll([own, .. old]);
    }

    /// <param name="queue">The queue to consume.</param>
    /// <param name="subscription">The handler that gets its events.</param>
    /// <param name="prepareAsync">Sets the queue up; false when there is nothing to consume.</param>
    /// <param name="stoppingToken">Ends it.</param>
    private async Task KeepConsumingAsync(string queue, EventSubscription subscription, Func<string, Task<bool>> prepareAsync, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                if (!await prepareAsync(queue)) return;

                var reason = await ConsumeUntilItEndsAsync(queue, subscription, stoppingToken);
                RabbitMqLog.ConsumerEnded(logger, queue, subscription.Handler, reason, reconnectDelay.TotalSeconds);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                RabbitMqLog.CannotConsume(logger, exception, queue, subscription.Handler, reconnectDelay.TotalSeconds);
            }

            await Task.Delay(reconnectDelay, stoppingToken);
        }
    }

    // Returns why RabbitMQ ended it.
    private async Task<string> ConsumeUntilItEndsAsync(string queue, EventSubscription subscription, CancellationToken stoppingToken)
    {
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiving = new ConcurrentDictionary<Task, bool>();
        var channel = await connection.OpenChannelAsync(confirmPublishing: false, stoppingToken);
        try
        {
            channel.ChannelShutdownAsync += (_, shutdown) =>
            {
                ended.TrySetResult(shutdown.ReplyText);
                return Task.CompletedTask;
            };
            await channel.BasicQosAsync(prefetchSize: 0, options.PrefetchCount, global: false, stoppingToken);

            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.UnregisteredAsync += (_, _) =>
            {
                ended.TrySetResult("the consumer was cancelled, as when the queue is deleted");
                return Task.CompletedTask;
            };
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                var receive = ReceiveAsync(channel, subscription, delivery, stoppingToken);
                receiving.TryAdd(receive, true);
                try
                {
                    await receive;
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested || !channel.IsOpen)
                {
                    // It was not acknowledged: RabbitMQ brings it again, and the inbox recognizes it when it was stored.
                }
                finally
                {
                    receiving.TryRemove(receive, out var _);
                }
            };
            await channel.BasicConsumeAsync(queue, autoAck: false, consumer, stoppingToken);

            return await ended.Task.WaitAsync(stoppingToken);
        }
        finally
        {
            // An event that is being stored is acknowledged first: otherwise RabbitMQ brings it again after a restart.
            await Task.WhenAll(receiving.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await channel.DisposeAsync();
        }
    }

    private async Task ReceiveAsync(IChannel channel, EventSubscription subscription, BasicDeliverEventArgs delivery, CancellationToken stoppingToken)
    {
        var handler = subscription.Handler;
        if (ToEnvelope(delivery) is not { } envelope)
        {
            // It would come back forever: RabbitMQ drops it, or moves it to the dead-letter exchange of the queue.
            RabbitMqLog.Unreadable(logger, delivery.RoutingKey, handler);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, stoppingToken);
            return;
        }

        // The queue is still bound to it. Another version of the app may handle it, during a deployment for one: so the event
        // goes into the outbox, where that version can take it, and the binding stays.
        if (!subscription.Events.Contains(envelope.EventType) && notHandled.TryAdd((handler, envelope.EventType), true))
        {
            RabbitMqLog.NotHandled(logger, topology.QueueOf(handler), envelope.EventType, handler, delivery.RoutingKey, options.Exchange);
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
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            RabbitMqTelemetry.Fail(activity, exception);
            RabbitMqLog.CannotStore(logger, exception, envelope.EventType, handler, options.RedeliveryDelay.TotalSeconds);
            await Task.Delay(options.RedeliveryDelay, stoppingToken);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, stoppingToken);
            return;
        }

        // It is stored: also when the app stops right now.
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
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
    [LoggerMessage(Level = LogLevel.Error, Message = "The queue {Queue} of {Handler} cannot be consumed; trying again in {DelaySeconds} seconds")]
    public static partial void CannotConsume(ILogger logger, Exception exception, string queue, string handler, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RabbitMQ ended the consumer of the queue {Queue} of {Handler}: {Reason}. It is set up again in {DelaySeconds} seconds")]
    public static partial void ConsumerEnded(ILogger logger, string queue, string handler, string reason, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The queue {Queue} exists with other arguments than those in RabbitMqOptions.QueueArguments, and is used as it is: {Reason}. Set a policy in RabbitMQ, or delete the queue once it is empty")]
    public static partial void OtherArguments(ILogger logger, string queue, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The queue {Queue} still gets {Event}, which {Handler} does not handle. Once no version of the app handles it anymore, remove the binding {RoutingKey} between the exchange {Exchange} and the queue: until then, the Dispatcher tries it and gives up on it")]
    public static partial void NotHandled(ILogger logger, string queue, string @event, string handler, string routingKey, string exchange);

    [LoggerMessage(Level = LogLevel.Error, Message = "A message with routing key {RoutingKey} for {Handler} is not an event of Net.Dispatcher; it was rejected")]
    public static partial void Unreadable(ILogger logger, string routingKey, string handler);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Event} for {Handler} could not be stored in the outbox; it goes back to its queue in {DelaySeconds} seconds")]
    public static partial void CannotStore(ILogger logger, Exception exception, string @event, string handler, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The queue {Queue} has an old name of {Handler}: it is unbound, and what is left in it goes to that handler. Delete the queue once it is empty, and remove the alias")]
    public static partial void TakingInOldQueue(ILogger logger, string queue, string handler);
}
