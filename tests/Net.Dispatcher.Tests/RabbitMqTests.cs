using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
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

    [Fact]
    public async Task An_event_goes_through_RabbitMQ_to_the_handlers_of_the_app_as_its_user()
    {
        Assert.SkipWhen(rabbitMqUri is null, "RABBITMQ_URI is not set.");
        var exchange = $"net.dispatcher.tests.{Guid.NewGuid():N}";
        var deliveries = new Deliveries();
        await using var app = CreateApp(exchange, queuePrefix: "app.", deliveries);
        await StartAsync(app, exchange, "app.");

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
        var exchange = $"net.dispatcher.tests.{Guid.NewGuid():N}";
        var billing = new Deliveries();
        var shipping = new Deliveries();
        await using var billingApp = CreateApp(exchange, queuePrefix: "billing.", billing);
        await using var shippingApp = CreateApp(exchange, queuePrefix: "shipping.", shipping);
        await StartAsync(billingApp, exchange, "billing.");
        await StartAsync(shippingApp, exchange, "shipping.");

        await billingApp.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        // Each app archives the note, and gets the NoteArchived of both.
        await Eventually.HoldsAsync(() => billing.Of(nameof(AddNote.NoteArchived)) is ["a", "a"], "billing got both NoteArchived events");
        await Eventually.HoldsAsync(() => shipping.Of(nameof(AddNote.NoteArchived)) is ["a", "a"], "shipping got both NoteArchived events");
        billing.Of(nameof(AddNote.NoteAdded)).Should().Equal("a");
        shipping.Of(nameof(AddNote.NoteAdded)).Should().Equal("a");
    }

    private static TestApp CreateApp(string exchange, string queuePrefix, Deliveries deliveries) =>
        TestApp.Create(RabbitMqTestFeatures.Types, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>()
                .WithEvents()
                .WithRabbitMq(options =>
                {
                    options.Uri = new Uri(rabbitMqUri!);
                    options.Exchange = exchange;
                    options.QueuePrefix = queuePrefix;
                });
            dispatcher.Services.AddSingleton(deliveries);
        }, ada);

    /// <summary>Starts the app, and waits until its queue consumes: an event published before then would not reach it.</summary>
    private static async Task StartAsync(TestApp app, string exchange, string queuePrefix)
    {
        await app.StartHostedServicesAsync();

        var queue = queuePrefix + EventNames.Of(typeof(AddNote.Archivist));
        var factory = new ConnectionFactory { Uri = new Uri(rabbitMqUri!) };
        await using var connection = await factory.CreateConnectionAsync(CancellationToken);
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
}
