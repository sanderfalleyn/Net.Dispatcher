using System.Diagnostics;
using System.Reflection;

namespace Net.Dispatcher;

/// <summary>The spans of RabbitMQ, under the same source as those of the Dispatcher, with the OpenTelemetry messaging tags.</summary>
internal static class RabbitMqTelemetry
{
    /// <summary>The source of RabbitMQ.Client's own span of a delivery to a consumer.</summary>
    public const string ClientSubscriberSourceName = "RabbitMQ.Client.Subscriber";

    public static readonly ActivitySource Source = new(
        DispatcherTelemetry.ActivitySourceName,
        typeof(RabbitMqTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>The parent that <paramref name="traceParent"/> names; default when it names none, so a span falls back on the current one.</summary>
    public static ActivityContext ParentOf(string? traceParent) =>
        ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out var parent) ? parent : default;

    /// <summary>The tags of a message, on the publish span of the Dispatcher or on the span of a receive.</summary>
    public static void Tag(Activity? activity, string operation, RabbitMqOptions options, EventEnvelope envelope)
    {
        if (activity is null) return;

        activity.SetTag("messaging.system", "rabbitmq");
        activity.SetTag("messaging.operation.type", operation is "publish" ? "send" : "receive");
        activity.SetTag("messaging.operation.name", operation);
        activity.SetTag("messaging.destination.name", options.Exchange);
        activity.SetTag("messaging.rabbitmq.destination.routing_key", envelope.EventType);
        activity.SetTag("messaging.message.id", envelope.EventId.ToString());
    }

    /// <summary>Marks <paramref name="activity"/> as failed by <paramref name="exception"/>.</summary>
    public static void Fail(Activity? activity, Exception exception)
    {
        if (activity is null) return;

        activity.SetStatus(ActivityStatusCode.Error);
        activity.SetTag("error.type", exception.GetType().FullName);
        activity.AddException(exception);
    }
}
