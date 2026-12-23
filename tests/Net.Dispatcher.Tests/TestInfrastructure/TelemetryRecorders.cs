using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>
/// Starts a trace of its own, the current one from here on, and records the spans of the Dispatcher in it. A listener
/// hears every test, so it records only spans of its own trace: tests that run at the same time do not mix.
/// </summary>
public sealed class SpanRecorder : IDisposable
{
    private readonly Activity root;
    private readonly ActivityListener listener;
    private readonly ConcurrentQueue<Activity> spans = new();

    public SpanRecorder()
    {
        root = new Activity("test").SetIdFormat(ActivityIdFormat.W3C).Start();
        var traceId = root.TraceId;
        listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DispatcherTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceId == traceId ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == traceId)
                {
                    spans.Enqueue(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
    }

    /// <summary>The span of the test itself, the parent of the first span of the Dispatcher.</summary>
    public Activity Root => root;

    /// <summary>The spans that ended, in the order they ended.</summary>
    public IReadOnlyList<Activity> Spans => [.. spans];

    /// <summary>The one span called <paramref name="name"/>.</summary>
    public Activity Named(string name) => Spans.Should().ContainSingle(span => span.DisplayName == name).Subject;

    public void Dispose()
    {
        listener.Dispose();
        root.Stop();
    }
}

/// <summary>A measurement of the Dispatcher: the instrument, the value and its tags.</summary>
public sealed record Measured(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

/// <summary>Records what the Dispatcher of one app measures: only the meter of its own <see cref="IMeterFactory"/>.</summary>
public sealed class MetricRecorder : IDisposable
{
    private readonly MeterListener listener = new();
    private readonly ConcurrentQueue<Measured> measurements = new();

    public MetricRecorder(IServiceProvider services)
    {
        var factory = services.GetRequiredService<IMeterFactory>();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Scope == factory && instrument.Meter.Name == DispatcherTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Enqueue(new Measured(instrument.Name, value, tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value))));
        listener.Start();
    }

    /// <summary>The measurements of <paramref name="instrument"/>, in order.</summary>
    public IReadOnlyList<Measured> Of(string instrument) => [.. measurements.Where(measured => measured.Instrument == instrument)];

    public void Dispose() => listener.Dispose();
}
