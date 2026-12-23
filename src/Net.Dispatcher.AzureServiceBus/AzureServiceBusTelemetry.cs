using System.Diagnostics;
using System.Reflection;

namespace Net.Dispatcher;

/// <summary>The spans of Azure Service Bus, under the same source as those of the Dispatcher, with the OpenTelemetry messaging tags.</summary>
internal static class AzureServiceBusTelemetry
{
    /// <summary>What the sources of the Azure SDK's own spans start with.</summary>
    public const string ClientSourcePrefix = "Azure.Messaging.ServiceBus";

    public static readonly ActivitySource Source = new(
        DispatcherTelemetry.ActivitySourceName,
        typeof(AzureServiceBusTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>The parent that <paramref name="traceParent"/> names; default when it names none, so a span falls back on the current one.</summary>
    public static ActivityContext ParentOf(string? traceParent) =>
        ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out var parent) ? parent : default;

    /// <summary>The tags of a message, on the publish span of the Dispatcher or on the span of a receive.</summary>
    public static void Tag(Activity? activity, string operation, AzureServiceBusOptions options, EventEnvelope envelope)
    {
        if (activity is null) return;

        activity.SetTag("messaging.system", "servicebus");
        activity.SetTag("messaging.operation.type", operation is "publish" ? "send" : "receive");
        activity.SetTag("messaging.operation.name", operation);
        activity.SetTag("messaging.destination.name", options.Topic);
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
