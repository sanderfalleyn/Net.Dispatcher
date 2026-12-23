using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.EventTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>
/// The spans and measurements of <see cref="DispatcherTelemetry"/>: one span per Request and per delivery, in the trace
/// in which the event was raised.
/// </summary>
public sealed class TelemetryTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_command_gets_a_span_and_a_measurement_with_its_name_kind_and_outcome()
    {
        using var spans = new SpanRecorder();
        await using var events = EventApp.Create();
        using var metrics = new MetricRecorder(events.App.Services);

        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        var span = spans.Named("AddNote.Command");
        span.ParentSpanId.Should().Be(spans.Root.SpanId);
        span.Kind.Should().Be(ActivityKind.Internal);
        span.Status.Should().Be(ActivityStatusCode.Unset);
        span.GetTagItem("dispatcher.request.name").Should().Be("AddNote.Command");
        span.GetTagItem("dispatcher.request.kind").Should().Be("command");
        span.GetTagItem("dispatcher.outcome").Should().Be("success");
        var measured = metrics.Of("dispatcher.request.duration").Should().ContainSingle().Subject;
        measured.Value.Should().BeGreaterThanOrEqualTo(0);
        measured.Tags["dispatcher.request.name"].Should().Be("AddNote.Command");
        measured.Tags["dispatcher.request.kind"].Should().Be("command");
        measured.Tags["dispatcher.outcome"].Should().Be("success");
    }

    [Fact]
    public async Task A_rejected_request_is_measured_as_rejected_and_is_no_error()
    {
        using var spans = new SpanRecorder();
        await using var app = TestApp.Create();
        using var metrics = new MetricRecorder(app.Services);

        var send = () => app.Dispatcher.SendAsync(new PipelineTestFeatures.Echo.Request(""), CancellationToken);

        await send.Should().ThrowAsync<InvalidRequestException>();
        var span = spans.Named("Echo.Request");
        span.Status.Should().Be(ActivityStatusCode.Unset);
        span.GetTagItem("dispatcher.request.kind").Should().Be("query");
        span.GetTagItem("dispatcher.outcome").Should().Be("invalid");
        var measured = metrics.Of("dispatcher.request.duration").Should().ContainSingle().Subject;
        measured.Tags["dispatcher.outcome"].Should().Be("invalid");
        measured.Tags.Should().NotContainKey("error.type");
    }

    [Fact]
    public async Task A_failed_request_is_an_error_on_its_span_and_in_its_measurement()
    {
        using var spans = new SpanRecorder();
        await using var events = EventApp.Create();
        using var metrics = new MetricRecorder(events.App.Services);

        var send = () => events.App.Dispatcher.SendAsync(new AddNote.Command("a", FailAfterRaising: true), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>();
        var span = spans.Named("AddNote.Command");
        span.Status.Should().Be(ActivityStatusCode.Error);
        span.GetTagItem("dispatcher.outcome").Should().Be("failed");
        span.GetTagItem("error.type").Should().Be("System.InvalidOperationException");
        span.Events.Select(spanEvent => spanEvent.Name).Should().Contain("exception");
        var measured = metrics.Of("dispatcher.request.duration").Should().ContainSingle().Subject;
        measured.Tags["dispatcher.outcome"].Should().Be("failed");
        measured.Tags["error.type"].Should().Be("System.InvalidOperationException");
    }

    [Fact]
    public async Task An_event_handler_runs_in_the_trace_of_the_command_that_raised_its_event()
    {
        using var spans = new SpanRecorder();
        await using var events = EventApp.Create();
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);
        var rows = await events.App.OutboxAsync();

        await events.App.DeliverEventsAsync();

        var command = spans.Named("AddNote.Command");
        rows.Should().HaveCount(2).And.OnlyContain(row => row.TraceParent == command.Id);
        var archive = spans.Named("AddNote.ArchiveNote");
        archive.ParentSpanId.Should().Be(command.SpanId);
        archive.Kind.Should().Be(ActivityKind.Consumer);
        archive.GetTagItem("dispatcher.event.name").Should().Be(EventNames.Of(typeof(AddNote.NoteAdded)));
        archive.GetTagItem("dispatcher.event.handler").Should().Be(EventNames.Of(typeof(AddNote.ArchiveNote)));
        archive.GetTagItem("dispatcher.event.attempt").Should().Be(1);
        archive.GetTagItem("dispatcher.outcome").Should().Be("success");
        spans.Named("AddNote.RecordNoteAdded").ParentSpanId.Should().Be(command.SpanId);

        // ArchiveNote raised NoteArchived: its handler joins the trace below the span of ArchiveNote.
        spans.Named("AddNote.RecordNoteArchived").ParentSpanId.Should().Be(archive.SpanId);
    }

    [Fact]
    public async Task A_failed_delivery_is_an_error_on_its_span_and_measured_as_a_retry()
    {
        using var spans = new SpanRecorder();
        await using var events = EventApp.Create();
        using var metrics = new MetricRecorder(events.App.Services);
        events.Failures.Fail("a", times: 1);
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();

        var archive = spans.Named("AddNote.ArchiveNote");
        archive.Status.Should().Be(ActivityStatusCode.Error);
        archive.GetTagItem("dispatcher.outcome").Should().Be("retry");
        archive.GetTagItem("error.type").Should().Be("System.InvalidOperationException");
        var deliveries = metrics.Of("dispatcher.event.delivery.duration");
        deliveries.Should().HaveCount(2);
        deliveries.Single(measured => Equals(measured.Tags["dispatcher.event.destination"], EventNames.Of(typeof(AddNote.ArchiveNote))))
            .Tags["dispatcher.outcome"].Should().Be("retry");
        deliveries.Single(measured => Equals(measured.Tags["dispatcher.event.destination"], EventNames.Of(typeof(AddNote.RecordNoteAdded))))
            .Tags["dispatcher.outcome"].Should().Be("success");

        // The clock stands still: the events waited no time at all.
        metrics.Of("dispatcher.event.delivery.delay").Select(measured => measured.Value).Should().Equal(0, 0);
    }

    [Fact]
    public async Task With_a_publisher_the_event_carries_the_trace_of_its_publish_span()
    {
        using var spans = new SpanRecorder();
        await using var events = EventApp.Create(more: (dispatcher, _) => dispatcher.WithEventPublisher<RecordingPublisher>());
        await events.App.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        await events.App.DeliverEventsAsync();

        var publish = spans.Named($"publish {EventNames.Of(typeof(AddNote.NoteAdded))}");
        publish.Kind.Should().Be(ActivityKind.Producer);
        publish.ParentSpanId.Should().Be(spans.Named("AddNote.Command").SpanId);
        publish.GetTagItem("dispatcher.outcome").Should().Be("success");
        var publisher = (RecordingPublisher)events.App.Services.GetRequiredService<IEventPublisher>();
        publisher.Published.Should().ContainSingle().Which.TraceParent.Should().Be(publish.Id);
    }

    [Fact]
    public async Task A_received_event_is_handled_in_the_trace_it_arrived_with()
    {
        using var spans = new SpanRecorder();
        await using var events = EventApp.Create();
        var receiver = events.App.Services.GetRequiredService<IEventReceiver>();
        string? publishedIn;
        ActivitySpanId publishSpan;
        using (var publish = new Activity("publish in another app").Start())
        {
            publishedIn = publish.Id;
            publishSpan = publish.SpanId;
        }

        var envelope = new EventEnvelope(Guid.NewGuid(), EventNames.Of(typeof(AddNote.NoteAdded)), """{"Id":"b"}""", UserId: null, UserName: null, Depth: 1)
        {
            TraceParent = publishedIn,
        };
        await receiver.ReceiveAsync(envelope, EventNames.Of(typeof(AddNote.RecordNoteAdded)), CancellationToken);
        await events.App.DeliverEventsAsync();

        var handler = spans.Named("AddNote.RecordNoteAdded");
        handler.TraceId.Should().Be(spans.Root.TraceId);
        handler.ParentSpanId.Should().Be(publishSpan);
    }
}
