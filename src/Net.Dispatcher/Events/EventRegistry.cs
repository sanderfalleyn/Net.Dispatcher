namespace Net.Dispatcher.Events;

/// <summary>The event types and event handlers of the app, found by WithEvents among the types of AddDispatcher.</summary>
internal sealed class EventRegistry
{
    private readonly Dictionary<string, Type> eventTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Type> handlerTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, List<Type>> handlersByEvent = [];

    public bool IsEnabled { get; private set; }

    public IReadOnlyCollection<Type> HandlerTypes => handlerTypes.Values;

    public IReadOnlyList<EventSubscription> Subscriptions { get; private set; } = [];

    public void Enable(IEnumerable<Type> types)
    {
        foreach (var type in types)
        {
            if (typeof(IEvent).IsAssignableFrom(type))
            {
                eventTypes[EventNames.Of(type)] = type;
            }

            foreach (var eventType in EventsHandledBy(type))
            {
                eventTypes[EventNames.Of(eventType)] = eventType;
                handlerTypes[EventNames.Of(type)] = type;
                if (!handlersByEvent.TryGetValue(eventType, out var handlers))
                {
                    handlers = [];
                    handlersByEvent[eventType] = handlers;
                }

                handlers.Add(type);
            }
        }

        Subscriptions = [.. handlerTypes.Values.Select(handler => new EventSubscription(EventNames.Of(handler), [.. EventsHandledBy(handler).Select(EventNames.Of)]))];
        IsEnabled = true;
    }

    public static IEnumerable<Type> EventsHandledBy(Type type) =>
        type.GetInterfaces()
            .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IEventHandler<>))
            .Select(contract => contract.GetGenericArguments()[0]);

    public IReadOnlyList<Type> HandlersOf(Type eventType) => handlersByEvent.TryGetValue(eventType, out var handlers) ? handlers : [];

    public Type EventType(string name) =>
        eventTypes.TryGetValue(name, out var type) ? type : throw new InvalidOperationException($"This app has no event type {name}.");

    public Type HandlerType(string name) =>
        handlerTypes.TryGetValue(name, out var type) ? type : throw new InvalidOperationException($"This app has no event handler {name}.");
}
