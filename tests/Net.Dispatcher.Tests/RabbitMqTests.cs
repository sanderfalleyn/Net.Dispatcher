using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Net.Dispatcher.Tests.TestInfrastructure;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using static Net.Dispatcher.Tests.RabbitMqNamedTestFeatures;
using static Net.Dispatcher.Tests.RabbitMqTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>
/// WithRabbitMq: Net.Dispatcher.RabbitMQ, against the RabbitMQ at RABBITMQ_URI, such as the service container of CI.
/// Without it, these tests are skipped.
/// </summary>
public sealed class RabbitMqTests
{
    private static readonly string? rabbitMqUri = Environment.GetEnvironmentVariable("RABBITMQ_URI");

    private static readonly ClaimsPrincipal ada = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Name, "Ada")],
        authenticationType: "Test"));

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private static string Archivist => EventNames.Of(typeof(AddNote.Archivist));

    [Fact]
    public async Task An_event_goes_through_RabbitMQ_to_the_handlers_of_the_app_as_its_user()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");
        var exchange = NewExchange();
        var deliveries = new Deliveries();
        await using var app = CreateApp(RabbitMqTestFeatures.Types, exchange, queuePrefix: "app.", deliveries);
        await StartAsync(app, exchange, "app." + Archivist);

        await app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await Eventually.HoldsAsync(() => deliveries.Of(nameof(AddNote.NoteArchived)) is ["a"], "NoteArchived came back through RabbitMQ");
        deliveries.All.Should().Equal(
            new Delivery(nameof(AddNote.NoteAdded), "a", IsAuthenticated: true, UserId: "user-1", UserName: "Ada", IsAdmin: false),
            new Delivery(nameof(AddNote.NoteArchived), "a", IsAuthenticated: true, UserId: "user-1", UserName: "Ada", IsAdmin: false));
        await Eventually.HoldsAsync(async () => await app.OutboxAsync() is [], "the outbox is empty");
    }

    [Fact]
    public async Task Every_app_on_the_exchange_gets_the_event_through_queues_of_its_own()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");
        var exchange = NewExchange();
        var billing = new Deliveries();
        var shipping = new Deliveries();
        await using var billingApp = CreateApp(RabbitMqTestFeatures.Types, exchange, queuePrefix: "billing.", billing);
        await using var shippingApp = CreateApp(RabbitMqTestFeatures.Types, exchange, queuePrefix: "shipping.", shipping);
        await StartAsync(billingApp, exchange, "billing." + Archivist);
        await StartAsync(shippingApp, exchange, "shipping." + Archivist);

        await billingApp.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        // Each app archives the note, and gets the NoteArchived of both.
        await Eventually.HoldsAsync(() => billing.Of(nameof(AddNote.NoteArchived)) is ["a", "a"], "billing got both NoteArchived events");
        await Eventually.HoldsAsync(() => shipping.Of(nameof(AddNote.NoteArchived)) is ["a", "a"], "shipping got both NoteArchived events");
        billing.Of(nameof(AddNote.NoteAdded)).Should().Equal("a");
        shipping.Of(nameof(AddNote.NoteAdded)).Should().Equal("a");
    }

    [Fact]
    public async Task The_trace_of_a_command_goes_on_through_RabbitMQ_into_its_handlers()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");

        // The app starts inside the trace too: a span that is current at the start is no parent of what arrives.
        using var spans = new SpanRecorder();
        var exchange = NewExchange();
        var prefix = NewQueuePrefix();
        var deliveries = new Deliveries();
        await using var app = CreateApp(RabbitMqTestFeatures.Types, exchange, prefix, deliveries);
        await StartAsync(app, exchange, prefix + Archivist);

        await app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
        await Eventually.HoldsAsync(() => deliveries.Of(nameof(AddNote.NoteArchived)) is ["a"], "NoteArchived came back through RabbitMQ");

        var noteAdded = EventNames.Of(typeof(AddNote.NoteAdded));
        var command = spans.Named("AddNote.Command");
        var publish = spans.Named($"publish {noteAdded}");
        var receive = spans.Named($"receive {noteAdded}");
        var handler = spans.Spans.Should().ContainSingle(span => span.DisplayName == "AddNote.Archivist" && Equals(span.GetTagItem("dispatcher.event.name"), noteAdded)).Subject;
        publish.ParentSpanId.Should().Be(command.SpanId);
        publish.Kind.Should().Be(ActivityKind.Producer);
        publish.GetTagItem("messaging.system").Should().Be("rabbitmq");
        publish.GetTagItem("messaging.destination.name").Should().Be(exchange);
        publish.GetTagItem("messaging.rabbitmq.destination.routing_key").Should().Be(noteAdded);
        receive.ParentSpanId.Should().Be(publish.SpanId);
        receive.Kind.Should().Be(ActivityKind.Consumer);
        receive.GetTagItem("dispatcher.event.handler").Should().Be(Archivist);
        handler.ParentSpanId.Should().Be(receive.SpanId);
    }

    [Fact]
    public async Task An_event_published_under_its_old_name_still_reaches_the_handler()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");
        var exchange = NewExchange();
        var prefix = NewQueuePrefix();
        var deliveries = new Deliveries();
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, exchange, prefix, deliveries);
        await StartAsync(app, exchange, prefix + Keeper);

        // Published by an app that still knows the event by its old name.
        await PublishAsync(exchange, OldNoteSaved, """{"Id":"old"}""");

        await Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)) is ["old"], "the event under its old name was delivered");
    }

    [Fact]
    public async Task The_queue_of_an_old_handler_name_is_unbound_and_what_is_left_in_it_is_delivered()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");
        var exchange = NewExchange();
        var prefix = NewQueuePrefix();
        var oldQueue = prefix + OldKeeper;
        var deliveries = new Deliveries();

        // What the app left before the handler was renamed: its queue under the old name, with an event in it.
        await using (var connection = await ConnectAsync())
        {
            await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
            await channel.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: CancellationToken);
            await channel.QueueDeclareAsync(oldQueue, durable: true, exclusive: false, autoDelete: false, cancellationToken: CancellationToken);
            await channel.QueueBindAsync(oldQueue, exchange, NoteSaved, cancellationToken: CancellationToken);
        }

        await PublishAsync(exchange, NoteSaved, """{"Id":"left"}""");

        await using (var app = CreateApp(RabbitMqNamedTestFeatures.Types, exchange, prefix, deliveries))
        {
            await StartAsync(app, exchange, prefix + Keeper);
            await Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)) is ["left"], "the event left in the old queue was delivered");
        }

        // With the app stopped, a new event waits in the queue of the new name only.
        await PublishAsync(exchange, NoteSaved, """{"Id":"new"}""");
        (await MessageCountAsync(oldQueue)).Should().Be(0);
        (await MessageCountAsync(prefix + Keeper)).Should().Be(1);
    }

    [Fact]
    public async Task A_message_that_is_no_event_goes_to_the_dead_letter_exchange_of_the_queue_arguments()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");
        var exchange = NewExchange();
        var prefix = NewQueuePrefix();
        var deadLetters = prefix + "dead-letters";
        await using (var connection = await ConnectAsync())
        {
            await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
            await channel.ExchangeDeclareAsync(deadLetters, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: CancellationToken);
            await channel.QueueDeclareAsync(deadLetters, durable: true, exclusive: false, autoDelete: false, cancellationToken: CancellationToken);
            await channel.QueueBindAsync(deadLetters, deadLetters, routingKey: "", cancellationToken: CancellationToken);
        }

        var connections = 0;
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, exchange, prefix, new Deliveries(), configure: options =>
        {
            options.QueueArguments["x-dead-letter-exchange"] = deadLetters;
            options.ConfigureConnection = _ => connections++;
        });
        await StartAsync(app, exchange, prefix + Keeper);

        await PublishAsync(exchange, NoteSaved, "{}", messageId: "no guid");

        await Eventually.HoldsAsync(async () => await MessageCountAsync(deadLetters) is 1, "the message was dead-lettered");
        connections.Should().Be(1);
    }

    [Fact]
    public async Task The_health_check_reaches_RabbitMQ()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");
        await using var app = CreateApp(RabbitMqTestFeatures.Types, NewExchange(), NewQueuePrefix(), new Deliveries(), dispatcher => dispatcher.Services.AddHealthChecks().AddDispatcherRabbitMq());

        var report = await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken);

        report.Entries["dispatcher-rabbitmq"].Status.Should().Be(HealthStatus.Healthy);
    }

    private static string NewExchange() => $"net.dispatcher.tests.{Guid.NewGuid():N}";

    private static string NewQueuePrefix() => $"tests.{Guid.NewGuid():N}.";

    private static TestApp CreateApp(IEnumerable<Type> features, string exchange, string queuePrefix, Deliveries deliveries, Action<DispatcherBuilder>? more = null, Action<RabbitMqOptions>? configure = null) =>
        TestApp.Create(features, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>()
                .WithEvents()
                .WithRabbitMq(options =>
                {
                    options.Uri = new Uri(rabbitMqUri!);
                    options.Exchange = exchange;
                    options.QueuePrefix = queuePrefix;
                    configure?.Invoke(options);
                });
            dispatcher.Services.AddSingleton(deliveries);
            more?.Invoke(dispatcher);
        }, ada);

    private static Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(rabbitMqUri!) }.CreateConnectionAsync(CancellationToken);

    /// <summary>Starts the app, and waits until <paramref name="queue"/> consumes: an event published before then would not reach it.</summary>
    private static async Task StartAsync(TestApp app, string exchange, string queue)
    {
        await app.StartHostedServicesAsync();

        await using var connection = await ConnectAsync();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            // A passive declare of a queue that does not exist yet closes the channel.
            await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
            try
            {
                if (await channel.QueueDeclarePassiveAsync(queue, CancellationToken) is { ConsumerCount: > 0 }) return;
            }
            catch (OperationInterruptedException)
            {
                // Not declared yet.
            }

            if (DateTime.UtcNow > deadline) throw new TimeoutException($"The queue {queue} on {exchange} has no consumer.");

            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken);
        }
    }

    /// <summary>Publishes an event as another app of the Dispatcher would, and waits until RabbitMQ has routed it.</summary>
    private static async Task PublishAsync(string exchange, string eventName, string payload, string? messageId = null)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            CancellationToken);
        var properties = new BasicProperties
        {
            MessageId = messageId ?? Guid.NewGuid().ToString(),
            Type = eventName,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = new Dictionary<string, object?> { ["net-dispatcher-depth"] = "1" },
        };
        await channel.BasicPublishAsync(exchange, eventName, mandatory: false, properties, Encoding.UTF8.GetBytes(payload), CancellationToken);
    }

    private static async Task<uint> MessageCountAsync(string queue)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        return (await channel.QueueDeclarePassiveAsync(queue, CancellationToken)).MessageCount;
    }
}
