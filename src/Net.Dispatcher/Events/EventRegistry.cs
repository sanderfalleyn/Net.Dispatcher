namespace Net.Dispatcher.Events;

/// <summary>The event types and event handlers of the app, found by WithEvents among the types of AddDispatcher.</summary>
internal sealed class EventRegistry
{
    // By name and by alias.
    private readonly Dictionary<string, Type> eventTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Type> handlerTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, List<Type>> handlersByEvent = [];
    private readonly List<Type> handlers = [];

    public bool IsEnabled { get; private set; }

    public IReadOnlyList<Type> HandlerTypes => handlers;

    public IReadOnlyList<EventSubscription> Subscriptions { get; private set; } = [];

    /// <exception cref="InvalidOperationException">A name is invalid, two events or two handlers share a name, or a handler could never get an event; the message lists every problem.</exception>
    public void Enable(IEnumerable<Type> types)
    {
        var problems = new List<string>();
        foreach (var type in types)
        {
            problems.AddRange(EventNames.ProblemsOf(type));
            if (typeof(IEvent).IsAssignableFrom(type))
            {
                Register(eventTypes, type, "events", problems);
            }

            var handled = EventsHandledBy(type).ToList();
            if (handled is []) continue;

            Register(handlerTypes, type, "event handlers", problems);
            handlers.Add(type);
            foreach (var eventType in handled)
            {
                // An interface is abstract too.
                if (eventType.IsAbstract)
                {
                    problems.Add($"{RequestNames.Of(type)} handles {RequestNames.Of(eventType)}, which is an interface or an abstract class, so it would never get an event: an event goes to the handlers of exactly its own type. Let it handle each of those events.");
                    continue;
                }

                // The event may come from another assembly, outside the types of AddDispatcher.
                problems.AddRange(EventNames.ProblemsOf(eventType));
                Register(eventTypes, eventType, "events", problems);
                if (!handlersByEvent.TryGetValue(eventType, out var handlersOfEvent))
                {
                    handlersOfEvent = [];
                    handlersByEvent[eventType] = handlersOfEvent;
                }

                handlersOfEvent.Add(type);
            }
        }

        if (problems is not []) throw new InvalidOperationException($"The Dispatcher cannot start:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Distinct(StringComparer.Ordinal).Select(problem => $"- {problem}"))}");

        Subscriptions = [.. handlers.Select(handler => new EventSubscription(
            EventNames.Of(handler),
            [.. EventsHandledBy(handler).SelectMany(EventNames.AllOf).Distinct(StringComparer.Ordinal)])
        {
            Aliases = EventNames.AliasesOf(handler),
        })];
        IsEnabled = true;
    }

    public static IEnumerable<Type> EventsHandledBy(Type type) =>
        type.GetInterfaces()
            .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IEventHandler<>))
            .Select(contract => contract.GetGenericArguments()[0]);

    public IReadOnlyList<Type> HandlersOf(Type eventType) => handlersByEvent.TryGetValue(eventType, out var handlersOfEvent) ? handlersOfEvent : [];

    public Type EventType(string name) =>
        eventTypes.TryGetValue(name, out var type) ? type : throw new InvalidOperationException($"This app has no event {name}.");

    public Type HandlerType(string name) =>
        handlerTypes.TryGetValue(name, out var type) ? type : throw new InvalidOperationException($"This app has no event handler {name}.");

    public Type? FindHandlerType(string name) => handlerTypes.GetValueOrDefault(name);

    // A name or alias that another type has already is a problem: the outbox and the broker could not tell them apart.
    private static void Register(Dictionary<string, Type> known, Type type, string kind, List<string> problems)
    {
        foreach (var name in EventNames.AllOf(type).Where(name => !string.IsNullOrWhiteSpace(name)))
        {
            if (known.TryGetValue(name, out var other) && other != type)
            {
                problems.Add($"Two {kind} are called \"{name}\": {other.FullName} and {type.FullName}. Give one of them another name with [{(kind is "events" ? "EventName" : "EventHandlerName")}].");
            }
            else
            {
                known[name] = type;
            }
        }
    }
}
