using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Net.Dispatcher;

/// <summary>
/// The queues of the app's event handlers, each bound to the events it handles. The consumer sets a queue up whenever it
/// starts to consume it; the publisher waits for all of them before its first event, which would otherwise be lost.
/// </summary>
internal sealed class RabbitMqTopology(RabbitMqConnection connection, RabbitMqOptions options, IEventReceiver receiver, ILogger<RabbitMqTopology> logger)
{
    private const ushort NotFound = 404;
    private const ushort PreconditionFailed = 406;
    private volatile bool isComplete;

    public string QueueOf(string handler) => options.QueuePrefix + handler;

    /// <summary>Declares and binds the queue of every handler, once.</summary>
    public async Task EnsureAllAsync(CancellationToken cancellationToken)
    {
        if (isComplete) return;

        foreach (var subscription in receiver.Subscriptions)
        {
            await EnsureQueueAsync(subscription, cancellationToken);
        }

        isComplete = true;
    }

    /// <summary>Declares the queue of a handler, and binds it to the events it handles.</summary>
    public async Task EnsureQueueAsync(EventSubscription subscription, CancellationToken cancellationToken)
    {
        var queue = QueueOf(subscription.Handler);
        await DeclareAsync(queue, cancellationToken);

        await using var channel = await connection.OpenChannelAsync(confirmPublishing: false, cancellationToken);
        foreach (var eventName in subscription.Events)
        {
            await channel.QueueBindAsync(queue, options.Exchange, eventName, cancellationToken: cancellationToken);
        }
    }

    /// <summary>Lets no more events into the queue of an old handler name; false when there is none.</summary>
    public async Task<bool> CloseOldQueueAsync(string queue, EventSubscription subscription, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(queue, cancellationToken)) return false;

        await using var channel = await connection.OpenChannelAsync(confirmPublishing: false, cancellationToken);
        foreach (var eventName in subscription.Events)
        {
            await channel.QueueUnbindAsync(queue, options.Exchange, eventName, cancellationToken: cancellationToken);
        }

        RabbitMqLog.TakingInOldQueue(logger, queue, subscription.Handler);
        return true;
    }

    // RabbitMQ closes the channel of a declare that it refuses: this one serves only for that.
    private async Task DeclareAsync(string queue, CancellationToken cancellationToken)
    {
        await using var channel = await connection.OpenChannelAsync(confirmPublishing: false, cancellationToken);
        try
        {
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, new Dictionary<string, object?>(options.QueueArguments), cancellationToken: cancellationToken);
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason is { ReplyCode: PreconditionFailed } reason)
        {
            // It is there, which is what counts.
            RabbitMqLog.OtherArguments(logger, queue, reason.ReplyText);
        }
    }

    private async Task<bool> ExistsAsync(string queue, CancellationToken cancellationToken)
    {
        await using var channel = await connection.OpenChannelAsync(confirmPublishing: false, cancellationToken);
        try
        {
            await channel.QueueDeclarePassiveAsync(queue, cancellationToken);
            return true;
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason is { ReplyCode: NotFound })
        {
            return false;
        }
    }
}
