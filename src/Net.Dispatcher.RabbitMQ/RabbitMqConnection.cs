using System.Text;
using RabbitMQ.Client;

namespace Net.Dispatcher;

/// <summary>The one connection of the app to RabbitMQ, opened when it is first needed. RabbitMQ.Client recovers it after a failure.</summary>
internal sealed class RabbitMqConnection(RabbitMqOptions options) : IAsyncDisposable
{
    public const string UserIdHeader = "net-dispatcher-user-id";
    public const string UserNameHeader = "net-dispatcher-user-name";
    public const string DepthHeader = "net-dispatcher-depth";

    // The W3C header, which RabbitMQ.Client's own tracing reads and writes as well.
    public const string TraceParentHeader = "traceparent";

    private readonly SemaphoreSlim gate = new(1, 1);
    private IConnection? connection;

    public async Task<IChannel> OpenChannelAsync(bool confirmPublishing, CancellationToken cancellationToken)
    {
        var open = await ConnectAsync(cancellationToken);
        var channel = await open.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: confirmPublishing, publisherConfirmationTrackingEnabled: confirmPublishing),
            cancellationToken);
        await channel.ExchangeDeclareAsync(options.Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken);
        return channel;
    }

    public static string? Text(IDictionary<string, object?>? headers, string name) =>
        headers?.TryGetValue(name, out var value) is true
            ? value switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                null => null,
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
            }
            : null;

    public async ValueTask DisposeAsync()
    {
        if (connection is { } open)
        {
            await open.CloseAsync();
            await open.DisposeAsync();
        }

        gate.Dispose();
    }

    private async Task<IConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        if (connection is { } existing) return existing;

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (connection is { } opened) return opened;

            var factory = new ConnectionFactory { Uri = options.Uri!, ClientProvidedName = "Net.Dispatcher" };
            options.ConfigureConnection?.Invoke(factory);
            connection = await factory.CreateConnectionAsync(cancellationToken);
            return connection;
        }
        finally
        {
            gate.Release();
        }
    }
}
