using System.Security.Claims;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Net.Dispatcher.Tests.TestInfrastructure;
using NSubstitute;
using static Net.Dispatcher.Tests.RabbitMqNamedTestFeatures;
using static Net.Dispatcher.Tests.RabbitMqTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>
/// Net.Dispatcher.AzureServiceBus against the emulator of Azure Service Bus, or a real namespace, at
/// SERVICEBUS_CONNECTION_STRING: what the fake of AzureServiceBusTests assumes. Without it, these tests are skipped.
/// Every test has a topic of its own, and removes it.
/// </summary>
public sealed class AzureServiceBusEmulatorTests : IAsyncDisposable
{
    private const string OwnSubscription = "app." + Keeper;
    private const string OldSubscription = "app." + OldKeeper;

    private static readonly string? connectionString = Environment.GetEnvironmentVariable("SERVICEBUS_CONNECTION_STRING");
    private static readonly string? administrationConnectionString = Environment.GetEnvironmentVariable("SERVICEBUS_ADMINISTRATION_CONNECTION_STRING");

    private static readonly ClaimsPrincipal ada = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Name, "Ada")],
        authenticationType: "Test"));

    private readonly string topic = $"tests.{Guid.NewGuid():N}";
    private readonly Deliveries deliveries = new();
    private readonly Lazy<ServiceBusClient> client = new(() => new ServiceBusClient(connectionString));
    private readonly Lazy<ServiceBusAdministrationClient> administration = new(() => new ServiceBusAdministrationClient(administrationConnectionString ?? connectionString));

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_goes_through_the_topic_to_the_handlers_of_the_app_as_its_user()
    {
        SkipWithoutServiceBus();
        await using var app = CreateApp(RabbitMqTestFeatures.Types);
        await app.StartHostedServicesAsync();

        await app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await Eventually.HoldsAsync(() => deliveries.Of(nameof(AddNote.NoteArchived)) is ["a"], "NoteArchived came back through the topic", TimeSpan.FromMinutes(1));
        deliveries.All.Should().Equal(
            new Delivery(nameof(AddNote.NoteAdded), "a", IsAuthenticated: true, UserId: "user-1", UserName: "Ada", IsAdmin: false),
            new Delivery(nameof(AddNote.NoteArchived), "a", IsAuthenticated: true, UserId: "user-1", UserName: "Ada", IsAdmin: false));
        await Eventually.HoldsAsync(async () => await app.OutboxAsync() is [], "the outbox is empty");
    }

    [Fact]
    public async Task The_first_event_waits_until_the_subscriptions_of_the_app_exist()
    {
        SkipWithoutServiceBus();
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);

        // Without the background services: the publisher comes before the consumer.
        await app.Dispatcher.SendAsync(new SaveNote.Command("first"), CancellationToken);
        await app.DeliverEventsAsync();

        (await app.OutboxAsync()).Should().BeEmpty();
        (await SubjectsInAsync(OwnSubscription)).Should().Equal(NoteSaved);
    }

    [Fact]
    public async Task What_is_left_under_an_old_handler_name_is_delivered_and_nothing_new_gets_in()
    {
        SkipWithoutServiceBus();
        await CreateTopicAsync();
        await CreateSubscriptionAsync(OldSubscription, NoteSaved);
        await SendAsync(NoteSaved, """{"Id":"left"}""");
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);

        await app.StartHostedServicesAsync();
        await WaitForAsync("left");
        await app.Dispatcher.SendAsync(new SaveNote.Command("new"), CancellationToken);
        await WaitForAsync("left", "new");

        (await RulesOfAsync(OldSubscription)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_CreateEntities_the_subscription_of_an_old_name_is_read_when_it_is_there(bool isThere)
    {
        SkipWithoutServiceBus();
        await CreateTopicAsync();
        if (isThere)
        {
            await CreateSubscriptionAsync(OldSubscription, NoteSaved);
            await SendAsync(NoteSaved, """{"Id":"left"}""");
        }

        await CreateSubscriptionAsync(OwnSubscription, NoteSaved);
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, options =>
        {
            options.CreateEntities = false;
            options.RedeliveryDelay = TimeSpan.FromSeconds(1);
        });

        // The old subscription still has its rule, so it gets the new event as well: the inbox recognizes the second one.
        await app.StartHostedServicesAsync();
        await app.Dispatcher.SendAsync(new SaveNote.Command("new"), CancellationToken);

        await WaitForAsync(isThere ? ["left", "new"] : ["new"]);
    }

    [Fact]
    public async Task A_rule_of_an_event_that_is_no_longer_handled_goes_and_a_rule_made_by_hand_stays()
    {
        SkipWithoutServiceBus();
        await CreateTopicAsync();
        await CreateSubscriptionAsync(OwnSubscription, "notes.removed");
        await administration.Value.CreateRuleAsync(topic, OwnSubscription, new CreateRuleOptions("by-hand", new CorrelationRuleFilter { Subject = "another.app.event" }), CancellationToken);
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);

        await app.StartHostedServicesAsync();

        await Eventually.HoldsAsync(async () => (await RulesOfAsync(OwnSubscription)).ToHashSet().SetEquals([NoteSaved, OldNoteSaved, "by-hand"]), "the rules are those of the handler, and the one made by hand");
    }

    [Fact]
    public async Task A_message_that_is_no_event_goes_to_the_dead_letter_queue()
    {
        SkipWithoutServiceBus();
        await CreateTopicAsync();
        await CreateSubscriptionAsync(OwnSubscription, NoteSaved);
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);
        await app.StartHostedServicesAsync();

        await SendAsync(NoteSaved, "{}", messageId: "no guid");

        await using var receiver = client.Value.CreateReceiver(topic, OwnSubscription, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        var dead = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(45), CancellationToken);
        dead.Should().NotBeNull();
        (dead.MessageId, dead.DeadLetterReason).Should().Be(("no guid", "NoEvent"));
    }

    [Fact]
    public async Task An_event_that_cannot_be_stored_comes_back_until_it_is()
    {
        SkipWithoutServiceBus();
        var attempts = 0;
        var events = Substitute.For<IEventReceiver>();
        events.Subscriptions.Returns([new EventSubscription(Keeper, [NoteSaved])]);
        events.ReceiveAsync(Arg.Any<EventEnvelope>(), Keeper, Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref attempts) is 1 ? Task.FromException(new InvalidOperationException("The database is down.")) : Task.CompletedTask);
        await CreateTopicAsync();
        await CreateSubscriptionAsync(OwnSubscription, NoteSaved);
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, options => options.RedeliveryDelay = TimeSpan.FromSeconds(1), dispatcher => dispatcher.Services.Replace(ServiceDescriptor.Singleton(events)));
        await app.StartHostedServicesAsync();

        await SendAsync(NoteSaved, """{"Id":"a"}""");

        await Eventually.HoldsAsync(() => Volatile.Read(ref attempts) is 2, "the event came back");
        await Eventually.HoldsAsync(async () => await SubjectsInAsync(OwnSubscription) is [], "the event was completed");
    }

    [Fact]
    public async Task The_health_check_tells_whether_the_topic_is_there()
    {
        SkipWithoutServiceBus();
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, more: AddHealthCheck);
        await using var withoutTopic = CreateApp(RabbitMqNamedTestFeatures.Types, options =>
        {
            options.CreateEntities = false;
            options.Topic = topic + ".missing";
        }, AddHealthCheck);

        (await StatusAsync(app)).Should().Be(HealthStatus.Healthy);
        (await StatusAsync(withoutTopic)).Should().Be(HealthStatus.Degraded);

        static void AddHealthCheck(DispatcherBuilder dispatcher) => dispatcher.Services.AddHealthChecks().AddDispatcherAzureServiceBus();

        static async Task<HealthStatus> StatusAsync(TestApp app) =>
            (await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken)).Entries["dispatcher-azure-service-bus"].Status;
    }

    public async ValueTask DisposeAsync()
    {
        if (connectionString is null) return;

        if (await administration.Value.TopicExistsAsync(topic))
        {
            await administration.Value.DeleteTopicAsync(topic);
        }

        if (client.IsValueCreated)
        {
            await client.Value.DisposeAsync();
        }
    }

    private static void SkipWithoutServiceBus() => Assert.SkipWhen(connectionString is null, "SERVICEBUS_CONNECTION_STRING is not set.");

    private TestApp CreateApp(IEnumerable<Type> features, Action<AzureServiceBusOptions>? configure = null, Action<DispatcherBuilder>? more = null) =>
        TestApp.Create(features, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>()
                .WithEvents()
                .WithAzureServiceBus(options =>
                {
                    options.ConnectionString = connectionString;
                    options.AdministrationConnectionString = administrationConnectionString;
                    options.Topic = topic;
                    options.SubscriptionPrefix = "app.";

                    // The most that the emulator allows; Azure itself allows 2000.
                    options.MaxDeliveryCount = 10;
                    configure?.Invoke(options);
                });
            dispatcher.Services.AddSingleton(deliveries);
            more?.Invoke(dispatcher);
        }, ada);

    private Task CreateTopicAsync() => administration.Value.CreateTopicAsync(topic, CancellationToken);

    /// <summary>A subscription that lets in <paramref name="eventName"/>, as the app would have made it.</summary>
    private Task CreateSubscriptionAsync(string subscription, string eventName) =>
        administration.Value.CreateSubscriptionAsync(
            new CreateSubscriptionOptions(topic, subscription),
            new CreateRuleOptions(eventName, new CorrelationRuleFilter { Subject = eventName }),
            CancellationToken);

    private async Task SendAsync(string eventName, string payload, string? messageId = null)
    {
        await using var sender = client.Value.CreateSender(topic);
        await sender.SendMessageAsync(
            new ServiceBusMessage(payload) { MessageId = messageId ?? Guid.NewGuid().ToString(), Subject = eventName, ApplicationProperties = { ["net-dispatcher-depth"] = "1" } },
            CancellationToken);
    }

    private Task WaitForAsync(params string[] ids) =>
        Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)).Order(StringComparer.Ordinal).SequenceEqual(ids), $"the handler got {string.Join(" and ", ids)} once", TimeSpan.FromMinutes(1));

    private async Task<List<string>> RulesOfAsync(string subscription)
    {
        var rules = new List<string>();
        await foreach (var rule in administration.Value.GetRulesAsync(topic, subscription, CancellationToken))
        {
            rules.Add(rule.Name);
        }

        return rules;
    }

    /// <summary>The names of the events that wait in a subscription, without taking them out.</summary>
    private async Task<List<string>> SubjectsInAsync(string subscription)
    {
        await using var receiver = client.Value.CreateReceiver(topic, subscription);
        return [.. (await receiver.PeekMessagesAsync(maxMessages: 10, cancellationToken: CancellationToken)).Select(message => message.Subject)];
    }
}
