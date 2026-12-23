using System.Diagnostics;
using System.Security.Claims;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Net.Dispatcher.Tests.TestInfrastructure;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Net.Dispatcher.Tests.RabbitMqNamedTestFeatures;
using static Net.Dispatcher.Tests.RabbitMqTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>
/// WithAzureServiceBus: Net.Dispatcher.AzureServiceBus, against <see cref="FakeServiceBus"/>. The last tests run against the
/// namespace, or the emulator, at SERVICEBUS_CONNECTION_STRING, and are skipped without it.
/// </summary>
public sealed class AzureServiceBusTests
{
    private const string Topic = "tests.events";

    private static readonly string? connectionString = Environment.GetEnvironmentVariable("SERVICEBUS_CONNECTION_STRING");

    private static readonly ClaimsPrincipal ada = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Name, "Ada")],
        authenticationType: "Test"));

    private readonly FakeServiceBus bus = new();
    private readonly Deliveries deliveries = new();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_goes_through_the_topic_to_the_handlers_of_the_app_as_its_user()
    {
        await using var app = CreateApp(RabbitMqTestFeatures.Types);
        await StartAsync(app, subscriptions: 1);

        await app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await Eventually.HoldsAsync(() => deliveries.Of(nameof(AddNote.NoteArchived)) is ["a"], "NoteArchived came back through the topic");
        deliveries.All.Should().Equal(
            new Delivery(nameof(AddNote.NoteAdded), "a", IsAuthenticated: true, UserId: "user-1", UserName: "Ada", IsAdmin: false),
            new Delivery(nameof(AddNote.NoteArchived), "a", IsAuthenticated: true, UserId: "user-1", UserName: "Ada", IsAdmin: false));
        await Eventually.HoldsAsync(async () => await app.OutboxAsync() is [], "the outbox is empty");
        var added = bus.Sent.First();
        added.Subject.Should().Be(EventNames.Of(typeof(AddNote.NoteAdded)));
        added.ContentType.Should().Be("application/json");
        added.Body.ToString().Should().Be("""{"Id":"a"}""");
        bus.SettledMessages.Should().HaveCount(2).And.OnlyContain(settled => settled.How == "completed");
    }

    [Fact]
    public async Task A_subscription_gets_a_rule_per_event_and_many_deliveries()
    {
        await using var app = CreateApp(RabbitMqTestFeatures.Types);

        await StartAsync(app, subscriptions: 1);

        bus.Topics.Should().Equal(Topic);
        var (subscription, rules) = bus.Subscriptions.Should().ContainSingle().Subject;
        subscription.Should().Be(OptionsOf(app).SubscriptionOf(EventNames.Of(typeof(AddNote.Archivist))));
        rules.Values.Should().BeEquivalentTo(EventNames.Of(typeof(AddNote.NoteAdded)), EventNames.Of(typeof(AddNote.NoteArchived)));
        bus.Created[subscription].MaxDeliveryCount.Should().Be(1000);
        bus.ProcessorOptions[subscription].AutoCompleteMessages.Should().BeFalse();
        bus.ProcessorOptions[subscription].MaxAutoLockRenewalDuration.Should().BeGreaterThan(OptionsOf(app).RedeliveryDelay);
    }

    [Fact]
    public async Task A_rule_of_an_event_that_is_no_longer_handled_goes_and_a_rule_made_by_hand_stays()
    {
        var subscription = "app." + Keeper;
        bus.Topics.Add(Topic);
        bus.Subscriptions[subscription] = new() { ["notes.removed"] = "notes.removed", ["by-hand"] = "another.app.event" };
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);

        await StartAsync(app, subscriptions: 1);

        bus.Subscriptions[subscription].Keys.Should().BeEquivalentTo(NoteSaved, OldNoteSaved, "by-hand");
    }

    [Fact]
    public async Task What_is_left_in_the_subscription_of_an_old_handler_name_is_delivered_and_nothing_new_gets_in()
    {
        var oldSubscription = "app." + OldKeeper;
        bus.Topics.Add(Topic);
        bus.Subscriptions[oldSubscription] = new() { [NoteSaved] = NoteSaved };
        bus.Leave(oldSubscription, EventMessage(NoteSaved, """{"Id":"left"}"""));
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);

        await StartAsync(app, subscriptions: 2);
        await Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)) is ["left"], "the event left in the old subscription was delivered");
        await app.Dispatcher.SendAsync(new SaveNote.Command("new"), CancellationToken);
        await Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)) is ["left", "new"], "the new event was delivered once");

        bus.Subscriptions[oldSubscription].Should().BeEmpty();

        // A message is settled after it is stored, so its handler may have run by then.
        await Eventually.HoldsAsync(() => bus.SettledMessages.Count is 2, "both messages were settled");
        bus.SettledMessages.Select(settled => settled.Subscription).Should().BeEquivalentTo(oldSubscription, "app." + Keeper);
    }

    [Fact]
    public async Task A_message_that_is_no_event_goes_to_the_dead_letter_queue()
    {
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);
        await StartAsync(app, subscriptions: 1);

        await bus.SendAsync(new ServiceBusMessage("{}") { MessageId = "no guid", Subject = NoteSaved });

        bus.SettledMessages.Should().ContainSingle().Which.How.Should().Be("dead-lettered");
        (await app.OutboxAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_that_cannot_be_stored_goes_back_to_its_subscription()
    {
        var receiver = Substitute.For<IEventReceiver>();
        receiver.Subscriptions.Returns([new EventSubscription(Keeper, [NoteSaved])]);
        receiver.ReceiveAsync(Arg.Any<EventEnvelope>(), Keeper, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("The database is down."));
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, options => options.RedeliveryDelay = TimeSpan.Zero, dispatcher => dispatcher.Services.Replace(ServiceDescriptor.Singleton(receiver)));
        await StartAsync(app, subscriptions: 1);

        await bus.SendAsync(EventMessage(NoteSaved, """{"Id":"a"}"""));

        bus.SettledMessages.Should().ContainSingle().Which.How.Should().Be("abandoned");
    }

    [Fact]
    public async Task An_event_that_was_stored_while_the_app_stops_does_not_come_back()
    {
        var receiver = Substitute.For<IEventReceiver>();
        receiver.Subscriptions.Returns([new EventSubscription(Keeper, [NoteSaved])]);
        receiver.ReceiveAsync(Arg.Any<EventEnvelope>(), Keeper, Arg.Any<CancellationToken>()).Returns(_ => bus.Stopping.CancelAsync());
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, more: dispatcher => dispatcher.Services.Replace(ServiceDescriptor.Singleton(receiver)));
        await StartAsync(app, subscriptions: 1);

        await bus.SendAsync(EventMessage(NoteSaved, """{"Id":"a"}"""));

        bus.SettledMessages.Should().ContainSingle().Which.How.Should().Be("completed");
    }

    [Fact]
    public async Task The_trace_of_a_command_goes_on_through_the_topic_into_its_handlers()
    {
        using var spans = new SpanRecorder();
        await using var app = CreateApp(RabbitMqTestFeatures.Types);
        await StartAsync(app, subscriptions: 1);

        await app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
        await Eventually.HoldsAsync(() => deliveries.Of(nameof(AddNote.NoteArchived)) is ["a"], "NoteArchived came back through the topic");

        var noteAdded = EventNames.Of(typeof(AddNote.NoteAdded));
        var publish = spans.Named($"publish {noteAdded}");
        var receive = spans.Named($"receive {noteAdded}");
        publish.ParentSpanId.Should().Be(spans.Named("AddNote.Command").SpanId);
        publish.GetTagItem("messaging.system").Should().Be("servicebus");
        publish.GetTagItem("messaging.destination.name").Should().Be(Topic);
        receive.ParentSpanId.Should().Be(publish.SpanId);
        receive.Kind.Should().Be(ActivityKind.Consumer);
    }

    [Fact]
    public async Task Without_CreateEntities_the_app_never_asks_for_the_manage_right()
    {
        bus.Topics.Add(Topic);
        bus.Subscriptions["app." + Keeper] = new() { [NoteSaved] = NoteSaved };
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, options => options.CreateEntities = false);
        await StartAsync(app, subscriptions: 1);

        await app.Dispatcher.SendAsync(new SaveNote.Command("a"), CancellationToken);

        await Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)) is ["a"], "the event was delivered");
        bus.AdministrationCalls.Should().Be(0);
    }

    [Fact]
    public async Task Without_CreateEntities_what_is_left_under_an_old_handler_name_is_delivered_too()
    {
        var oldSubscription = "app." + OldKeeper;
        bus.Topics.Add(Topic);
        bus.Subscriptions["app." + Keeper] = new() { [NoteSaved] = NoteSaved };
        bus.Subscriptions[oldSubscription] = new() { [NoteSaved] = NoteSaved };
        bus.Leave(oldSubscription, EventMessage(NoteSaved, """{"Id":"left"}"""));
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types, options => options.CreateEntities = false);

        await StartAsync(app, subscriptions: 2);

        await Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)) is ["left"], "the event left in the old subscription was delivered");
        bus.Subscriptions[oldSubscription].Should().NotBeEmpty();
        bus.AdministrationCalls.Should().Be(0);
    }

    [Fact]
    public async Task The_first_event_waits_until_the_subscriptions_of_the_app_exist()
    {
        await using var app = CreateApp(RabbitMqNamedTestFeatures.Types);

        // Without the background services: the publisher comes before the consumer.
        await app.Dispatcher.SendAsync(new SaveNote.Command("first"), CancellationToken);
        await app.DeliverEventsAsync();
        await StartAsync(app, subscriptions: 1);

        await Eventually.HoldsAsync(() => deliveries.Of(nameof(SaveNote.Saved)) is ["first"], "the first event was delivered");
    }

    [Fact]
    public async Task The_health_check_opens_a_link_to_the_topic()
    {
        await using var app = CreateApp(RabbitMqTestFeatures.Types, more: AddHealthCheck);
        await using var withoutTopic = CreateApp(RabbitMqTestFeatures.Types, options =>
        {
            options.CreateEntities = false;
            options.Topic = "missing";
        }, AddHealthCheck);

        (await StatusAsync(app)).Should().Be(HealthStatus.Healthy);
        (await StatusAsync(withoutTopic)).Should().Be(HealthStatus.Degraded);

        static void AddHealthCheck(DispatcherBuilder dispatcher) => dispatcher.Services.AddHealthChecks().AddDispatcherAzureServiceBus();

        static async Task<HealthStatus> StatusAsync(TestApp app) =>
            (await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken)).Entries["dispatcher-azure-service-bus"].Status;
    }

    [Theory]
    [InlineData("mail.welcome", "mail.welcome")]
    [InlineData("MyApp.Todos.CompleteTodo.SendMail", "MyApp.Todos.CompleteTodo.SendMail")]
    public void A_short_name_is_the_name_of_the_subscription(string handler, string subscription) =>
        new AzureServiceBusOptions().SubscriptionOf(handler).Should().Be(subscription);

    [Theory]
    [InlineData("MyCompany.MyApp.Features.Invoices.CompleteInvoice.SendTheInvoiceByMail")]
    [InlineData("MyApp.CompleteTodo+SendMail")]
    [InlineData(".mail")]
    [InlineData("mail.")]
    [InlineData("+")]
    public void Another_name_becomes_one_that_azure_allows(string handler)
    {
        var options = new AzureServiceBusOptions();

        var name = options.SubscriptionOf(handler);

        name.Should().MatchRegex("^[A-Za-z0-9]([A-Za-z0-9._-]{0,48}[A-Za-z0-9])?$");
        options.SubscriptionOf(handler).Should().Be(name);
        options.SubscriptionOf(handler + "2").Should().NotBe(name);
    }

    [Fact]
    public void WithAzureServiceBus_refuses_options_that_cannot_work()
    {
        Use(_ => { }).Should().Throw<ArgumentException>().WithMessage("Set either the ConnectionString*");
        Use(options => options.FullyQualifiedNamespace = "a.servicebus.windows.net").Should().Throw<ArgumentException>().WithMessage("Set the Credential*");
        Use(options => (options.ConnectionString, options.MaxConcurrentCalls) = ("x", 0)).Should().Throw<ArgumentException>().WithMessage("MaxConcurrentCalls*");
        Use(options => (options.ConnectionString, options.RedeliveryDelay) = ("x", TimeSpan.FromSeconds(-1))).Should().Throw<ArgumentException>().WithMessage("RedeliveryDelay*");

        static Action Use(Action<AzureServiceBusOptions> configure) => () => new ServiceCollection().AddDispatcher([]).WithEvents().WithAzureServiceBus(configure);
    }

    [Fact]
    public async Task An_event_goes_through_a_real_service_bus()
    {
        Assert.SkipWhen(connectionString is null, "SERVICEBUS_CONNECTION_STRING is not set.");
        await using var app = CreateRealApp($"tests.{Guid.NewGuid():N}");
        await app.StartHostedServicesAsync();

        // The outbox waits when the subscription is not there yet only if the topic is missing: raise until one arrives.
        await Eventually.HoldsAsync(async () =>
        {
            await app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);
            return deliveries.Of(nameof(AddNote.NoteArchived)) is not [];
        }, "NoteArchived came back through the topic", TimeSpan.FromMinutes(1));
    }

    private static AzureServiceBusOptions OptionsOf(TestApp app) => app.Services.GetRequiredService<AzureServiceBusOptions>();

    private static ServiceBusMessage EventMessage(string eventName, string payload) =>
        new(payload) { MessageId = Guid.NewGuid().ToString(), Subject = eventName, ApplicationProperties = { ["net-dispatcher-depth"] = "1" } };

    private TestApp CreateApp(IEnumerable<Type> features, Action<AzureServiceBusOptions>? configure = null, Action<DispatcherBuilder>? more = null) =>
        TestApp.Create(features, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>()
                .WithEvents()
                .WithAzureServiceBus(options =>
                {
                    options.ConnectionString = "not used by the fake";
                    options.Topic = Topic;
                    options.SubscriptionPrefix = "app.";
                    configure?.Invoke(options);
                });
            dispatcher.Services.Replace(ServiceDescriptor.Singleton(new AzureServiceBusClients(bus.CreateClient, bus.CreateAdministration)));
            dispatcher.Services.AddSingleton(deliveries);
            more?.Invoke(dispatcher);
        }, ada);

    private TestApp CreateRealApp(string topic) =>
        TestApp.Create(RabbitMqTestFeatures.Types, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>()
                .WithEvents()
                .WithAzureServiceBus(options =>
                {
                    options.ConnectionString = connectionString;
                    options.AdministrationConnectionString = Environment.GetEnvironmentVariable("SERVICEBUS_ADMINISTRATION_CONNECTION_STRING");
                    options.Topic = topic;
                });
            dispatcher.Services.AddSingleton(deliveries);
        }, ada);

    private async Task StartAsync(TestApp app, int subscriptions)
    {
        await app.StartHostedServicesAsync();
        await Eventually.HoldsAsync(() => bus.Running.Count == subscriptions, "the subscriptions are processed");
    }
}
