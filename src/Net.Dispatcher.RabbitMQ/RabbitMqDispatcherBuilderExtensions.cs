using Microsoft.Extensions.DependencyInjection;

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
}
