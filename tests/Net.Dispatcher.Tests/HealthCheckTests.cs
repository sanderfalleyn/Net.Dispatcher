using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.EventTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>AddDispatcherOutbox and AddDispatcherRabbitMq: the health checks of the events. RabbitMqTests has the one against a RabbitMQ that runs.</summary>
public sealed class HealthCheckTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_outbox_is_healthy_until_an_event_is_later_than_MaxDelay_and_the_polling_interval()
    {
        await using var events = EventApp.Create(
            options => options.PollingInterval = TimeSpan.FromSeconds(30),
            more: (dispatcher, _) => dispatcher.Services.AddHealthChecks().AddDispatcherOutbox());
        var empty = await CheckAsync(events.App);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        events.Clock.Advance(TimeSpan.FromSeconds(90));
        var inTime = await CheckAsync(events.App);
        events.Clock.Advance(TimeSpan.FromSeconds(1));
        var late = await CheckAsync(events.App);

        empty.Status.Should().Be(HealthStatus.Healthy);
        empty.Data["waiting"].Should().Be(0);
        inTime.Status.Should().Be(HealthStatus.Healthy);
        inTime.Data["waiting"].Should().Be(2);
        late.Status.Should().Be(HealthStatus.Degraded);
        late.Description.Should().Be("An event has been due for 91 seconds.");
        late.Data["late_seconds"].Should().Be(91d);
    }

    [Fact]
    public async Task An_event_that_waits_for_its_next_attempt_is_not_late()
    {
        await using var events = EventApp.Create(
            options => options.RetryDelay = _ => TimeSpan.FromHours(1),
            more: (dispatcher, _) => dispatcher.Services.AddHealthChecks().AddDispatcherOutbox());
        events.Failures.Fail("a", times: 1);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
        await events.App.DeliverEventsAsync();

        events.Clock.Advance(TimeSpan.FromMinutes(30));
        var waiting = await CheckAsync(events.App);

        waiting.Status.Should().Be(HealthStatus.Healthy);
        waiting.Data["waiting"].Should().Be(1);
        waiting.Data["late_seconds"].Should().Be(0d);
    }

    [Theory]
    [InlineData(0, HealthStatus.Unhealthy)]
    [InlineData(1, HealthStatus.Healthy)]
    public async Task The_outbox_fails_the_check_when_more_events_were_given_up_than_MaxGivenUp(int maxGivenUp, HealthStatus expected)
    {
        await using var events = EventApp.Create(
            options => options.MaxAttempts = 1,
            more: (dispatcher, _) => dispatcher.Services.AddHealthChecks().AddDispatcherOutbox(options => options.MaxGivenUp = maxGivenUp, failureStatus: HealthStatus.Unhealthy));
        events.Failures.Fail("a", times: 1);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
        await events.App.DeliverEventsAsync();

        var result = await CheckAsync(events.App);

        result.Status.Should().Be(expected);
        result.Data["given_up"].Should().Be(1);
        result.Data["waiting"].Should().Be(0);
    }

    [Fact]
    public async Task An_outbox_that_cannot_tell_its_status_fails_the_check()
    {
        await using var events = EventApp.Create(more: (dispatcher, _) =>
        {
            dispatcher.WithOutbox<MinimalOutbox>();
            dispatcher.Services.AddHealthChecks().AddDispatcherOutbox();
        });

        var result = await CheckAsync(events.App);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Exception.Should().BeOfType<NotSupportedException>().Which.Message.Should().Be("MinimalOutbox does not implement IOutbox.GetStatusAsync.");
    }

    [Fact]
    public async Task Without_events_or_RabbitMQ_the_checks_say_what_is_missing()
    {
        await using var app = TestApp.Create(PipelineTestFeatures.Types, (dispatcher, _) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>().WithFluentValidation();
            dispatcher.Services.AddHealthChecks().AddDispatcherOutbox().AddDispatcherRabbitMq();
        });

        var report = await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken);

        report.Entries["dispatcher-outbox"].Exception!.Message.Should().Contain("call WithEvents()");
        report.Entries["dispatcher-rabbitmq"].Exception!.Message.Should().Contain("call WithRabbitMq()");
    }

    [Fact]
    public async Task A_RabbitMQ_that_cannot_be_reached_fails_the_check()
    {
        // Nothing listens on port 1.
        await using var events = EventApp.Create(more: (dispatcher, _) =>
        {
            dispatcher.WithRabbitMq(options => options.Uri = new Uri("amqp://localhost:1/"));
            dispatcher.Services.AddHealthChecks().AddDispatcherRabbitMq(name: "rabbit", tags: ["ready"]);
        });

        var report = await events.App.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken);

        report.Entries["rabbit"].Status.Should().Be(HealthStatus.Degraded);
        report.Entries["rabbit"].Tags.Should().Equal("ready");
    }

    [Fact]
    public void The_options_of_the_outbox_check_must_be_in_range()
    {
        var builder = new ServiceCollection().AddHealthChecks();

        var negativeDelay = () => builder.AddDispatcherOutbox(options => options.MaxDelay = TimeSpan.FromSeconds(-1));
        var negativeCount = () => builder.AddDispatcherOutbox(options => options.MaxGivenUp = -1);

        negativeDelay.Should().Throw<ArgumentException>().WithMessage("MaxDelay cannot be negative.*");
        negativeCount.Should().Throw<ArgumentException>().WithMessage("MaxGivenUp cannot be negative.*");
    }

    private static async Task<HealthReportEntry> CheckAsync(TestApp app) =>
        (await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken)).Entries["dispatcher-outbox"];
}
