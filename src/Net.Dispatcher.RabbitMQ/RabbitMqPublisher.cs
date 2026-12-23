using System.Diagnostics;
using System.Globalization;
using System.Text;
using RabbitMQ.Client;

namespace Net.Dispatcher;

/// <summary>
/// Publishes an event to the exchange, persistent, and returns once RabbitMQ confirms it: the outbox removes it only then.
/// The body is the event as JSON; the user and the depth travel in headers.
/// </summary>
internal sealed class RabbitMqPublisher(RabbitMqConnection connection, RabbitMqTopology topology, RabbitMqOptions options) : IEventPublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private IChannel? channel;

    public async Task PublishAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var headers = new Dictionary<string, object?>
        {
            [RabbitMqConnection.UserIdHeader] = envelope.UserId,
            [RabbitMqConnection.UserNameHeader] = envelope.UserName,
            [RabbitMqConnection.DepthHeader] = envelope.Depth.ToString(CultureInfo.InvariantCulture),
        };
        if (envelope.TraceParent is { } traceParent)
        {
            headers[RabbitMqConnection.TraceParentHeader] = traceParent;
        }

        var properties = new BasicProperties
        {
            MessageId = envelope.EventId.ToString(),
            Type = envelope.EventType,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = headers,
        };

        // The Dispatcher's span of this publish, when the app records it.
        if (Activity.Current is { Kind: ActivityKind.Producer, Source.Name: DispatcherTelemetry.ActivitySourceName } publish)
        {
            RabbitMqTelemetry.Tag(publish, "publish", options, envelope);
        }

        // One channel publishes one event at a time.
        await gate.WaitAsync(cancellationToken);
        try
        {
            // The first event of a new app may come before its consumer has set up the queues.
            await topology.EnsureAllAsync(cancellationToken);

            if (channel is not { IsClosed: false })
            {
                if (channel is { } closed)
                {
                    await closed.DisposeAsync();
                }

                channel = await connection.OpenChannelAsync(confirmPublishing: true, cancellationToken);
            }

            // With publisher confirms, this throws when RabbitMQ refuses the event.
            await channel.BasicPublishAsync(options.Exchange, envelope.EventType, mandatory: false, properties, Encoding.UTF8.GetBytes(envelope.Payload), cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (channel is { } open)
        {
            await open.DisposeAsync();
        }

        gate.Dispose();
    }
}
