using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace Net.Dispatcher;

/// <summary>
/// The names under which the Dispatcher reports its traces and metrics, for OpenTelemetry:
/// <c>.WithTracing(tracing => tracing.AddSource(DispatcherTelemetry.ActivitySourceName))</c> and
/// <c>.WithMetrics(metrics => metrics.AddMeter(DispatcherTelemetry.MeterName))</c>. Without a listener, they cost nothing.
/// </summary>
public static class DispatcherTelemetry
{
    /// <summary>
    /// The <see cref="ActivitySource"/> of a span for every Request, for every delivery of an event to a handler or a
    /// publisher, and for every event that Net.Dispatcher.RabbitMQ receives.
    /// </summary>
    public const string ActivitySourceName = "Net.Dispatcher";

    /// <summary>
    /// The <see cref="Meter"/> of the histograms dispatcher.request.duration, dispatcher.event.delivery.duration and
    /// dispatcher.event.delivery.delay, all in seconds.
    /// </summary>
    public const string MeterName = "Net.Dispatcher";
}

/// <summary>The span names, tags and values that every package of the Dispatcher reports.</summary>
internal static class Telemetry
{
    public static readonly string? Version = typeof(Telemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    public static readonly ActivitySource Source = new(DispatcherTelemetry.ActivitySourceName, Version);

    public const string RequestName = "dispatcher.request.name";
    public const string RequestKind = "dispatcher.request.kind";
    public const string Outcome = "dispatcher.outcome";
    public const string Cached = "dispatcher.request.cached";
    public const string EventName = "dispatcher.event.name";
    public const string EventId = "dispatcher.event.id";
    public const string EventHandler = "dispatcher.event.handler";
    public const string EventDestination = "dispatcher.event.destination";
    public const string EventAttempt = "dispatcher.event.attempt";
    public const string ErrorType = "error.type";

    /// <summary>The value of <see cref="EventDestination"/> for a row that goes to the publisher.</summary>
    public const string Publisher = "publisher";

    /// <summary>The parent that <paramref name="traceParent"/> names; default when it names none, so a span falls back on the current one.</summary>
    public static ActivityContext ParentOf(string? traceParent) =>
        ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out var parent) ? parent : default;

    /// <summary>Marks <paramref name="activity"/> as failed by <paramref name="exception"/>.</summary>
    public static void Fail(Activity? activity, Exception exception)
    {
        if (activity is null) return;

        activity.SetStatus(ActivityStatusCode.Error);
        activity.SetTag(ErrorType, exception.GetType().FullName);
        activity.AddException(exception);
    }
}

/// <summary>The Dispatcher's histograms, on a <see cref="Meter"/> of the app's <see cref="IMeterFactory"/>.</summary>
internal sealed class DispatcherMetrics
{
    // The buckets of ASP.NET Core's http.server.request.duration: from 5 ms to 10 s.
    private static readonly InstrumentAdvice<double> durations = new()
    {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10],
    };

    // From a second to a day: an event may wait for a retry.
    private static readonly InstrumentAdvice<double> delays = new()
    {
        HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.5, 1, 5, 10, 30, 60, 300, 900, 3600, 21600, 86400],
    };

    public DispatcherMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(new MeterOptions(DispatcherTelemetry.MeterName) { Version = Telemetry.Version });
        RequestDuration = meter.CreateHistogram("dispatcher.request.duration", "s", "How long Requests take, by Request and outcome.", tags: null, durations);
        DeliveryDuration = meter.CreateHistogram("dispatcher.event.delivery.duration", "s", "How long the deliveries of events take, by event, destination and outcome.", tags: null, durations);
        DeliveryDelay = meter.CreateHistogram("dispatcher.event.delivery.delay", "s", "How long an event waited in the outbox before an attempt to deliver it began.", tags: null, delays);
    }

    public Histogram<double> RequestDuration { get; }

    public Histogram<double> DeliveryDuration { get; }

    public Histogram<double> DeliveryDelay { get; }
}
