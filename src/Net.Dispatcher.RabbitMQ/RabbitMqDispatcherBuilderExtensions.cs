using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Net.Dispatcher;

/// <summary>Sends the events of the Dispatcher through RabbitMQ.</summary>
public static class RabbitMqDispatcherBuilderExtensions
{
    /// <summary>
    /// Publishes every event from the outbox to a topic exchange of RabbitMQ, with the name of its type as routing key,
    /// instead of delivering it to the app's handlers directly. Each <see cref="IEventHandler{TEvent}"/> of the app gets a
    /// durable queue of its own on that exchange: what arrives there goes into the outbox, and from there to the handler.
    /// Other apps on the same exchange get the events too, and the app gets theirs. Call WithEvents first.
    /// </summary>
    /// <param name="builder">What AddDispatcher returned.</param>
    /// <param name="configure">Sets <see cref="RabbitMqOptions.Uri"/>, and changes the other options.</param>
    /// <returns><paramref name="builder"/>.</returns>
    /// <exception cref="InvalidOperationException">WithEvents was not called first, or a publisher was chosen already.</exception>
    /// <exception cref="ArgumentException">The Uri is missing, or another option is out of range.</exception>
    public static DispatcherBuilder WithRabbitMq(this DispatcherBuilder builder, Action<RabbitMqOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new RabbitMqOptions();
        configure(options);
        if (options.Uri is null) throw new ArgumentException("Set the Uri of RabbitMQ, such as amqp://user:password@host:5672/.", nameof(configure));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Exchange, nameof(configure));
        if (options.PrefetchCount < 1) throw new ArgumentException("PrefetchCount must be at least 1.", nameof(configure));
        if (options.RedeliveryDelay < TimeSpan.Zero) throw new ArgumentException("RedeliveryDelay cannot be negative.", nameof(configure));

        builder.WithEventPublisher<RabbitMqPublisher>();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<RabbitMqConnection>();
        builder.Services.AddSingleton<RabbitMqTopology>();
        builder.Services.AddHostedService<RabbitMqConsumerService>();
        return builder;
    }
}

/// <summary>How the Dispatcher uses RabbitMQ: set them in WithRabbitMq.</summary>
public sealed class RabbitMqOptions
{
    /// <summary>Where RabbitMQ runs, with its user and virtual host, such as <c>amqp://user:password@host:5672/</c>; amqps for TLS. Required.</summary>
    public Uri? Uri { get; set; }

    /// <summary>The durable topic exchange of the events; the Dispatcher declares it. Default net.dispatcher.events.</summary>
    public string Exchange { get; set; } = "net.dispatcher.events";

    /// <summary>
    /// Goes before the name of each handler's type to name its queue, such as "billing." for billing.MyApp.SendInvoice.
    /// The instances of one app share the queues, so each event reaches one of them. Default none.
    /// </summary>
    public string QueuePrefix { get; set; } = "";

    /// <summary>How many events a queue hands out before they are acknowledged; default 10.</summary>
    public ushort PrefetchCount { get; set; } = 10;

    /// <summary>How long to wait before an event that could not be stored goes back to its queue; default 5 seconds.</summary>
    public TimeSpan RedeliveryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The arguments of the queues, such as <c>x-dead-letter-exchange</c> for messages that are no event of Net.Dispatcher.
    /// RabbitMQ cannot change those of a queue that exists: the Dispatcher then uses the queue as it is, and logs a warning.
    /// Delete the queue once it is empty, or use a policy instead.
    /// </summary>
    public IDictionary<string, object?> QueueArguments { get; } = new Dictionary<string, object?>();

    /// <summary>
    /// Changes how the app connects, after the Dispatcher has set <see cref="Uri"/>: such as the client certificate in
    /// <see cref="ConnectionFactory.Ssl"/>, or the heartbeat. The Dispatcher restores a lost connection itself, so the
    /// automatic recovery of RabbitMQ.Client stays off.
    /// </summary>
    public Action<ConnectionFactory>? ConfigureConnection { get; set; }
}
