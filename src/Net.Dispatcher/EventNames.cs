using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Net.Dispatcher.Events;

namespace Net.Dispatcher;

/// <summary>
/// The name under which an event is stored in the outbox and published, such as "todo.completed", instead of the full name
/// of its type. With it, the type can be renamed or moved, and another app can receive the event with a type of its own.
/// </summary>
/// <param name="name">The name of the event: at most 255 bytes, without * or #.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class EventNameAttribute(string name) : Attribute
{
    /// <summary>The name of the event.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// Names the event had before, such as the full name of its type. An event stored or on its way under such a name is
    /// still delivered, and a message broker still brings it to the app's handlers. Remove an alias once no app publishes it.
    /// </summary>
    public string[] Aliases { get; set; } = [];
}

/// <summary>
/// The name under which the rows of an event handler are stored in the outbox, and the name of its queue or subscription at a message broker,
/// such as "mail.welcome", instead of the full name of its type. With it, the type can be renamed or moved.
/// </summary>
/// <param name="name">The name of the handler: at most 255 bytes, without * or #.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EventHandlerNameAttribute(string name) : Attribute
{
    /// <summary>The name of the handler.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// Names the handler had before, such as the full name of its type. A row stored under such a name is still delivered
    /// to it; the queue or subscription of such a name gets no new events, and what is left in it is taken in. Remove an
    /// alias once that queue is empty and deleted.
    /// </summary>
    public string[] Aliases { get; set; } = [];
}

/// <summary>The names under which events and their handlers are stored and published.</summary>
public static class EventNames
{
    private const int MaxBytes = 255;
    private static readonly ConcurrentDictionary<Type, KnownNames> names = new();

    /// <summary>
    /// The name of an event or event handler type: the name of its <see cref="EventNameAttribute"/> or
    /// <see cref="EventHandlerNameAttribute"/>, otherwise its full name, such as "MyApp.Todos.TodoCompleted".
    /// </summary>
    /// <param name="type">The event or handler type.</param>
    /// <returns>Its name.</returns>
    public static string Of(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return names.GetOrAdd(type, Read).Name;
    }

    /// <summary>The names a type had before, from the Aliases of its attribute.</summary>
    internal static IReadOnlyList<string> AliasesOf(Type type) => names.GetOrAdd(type, Read).Aliases;

    /// <summary>Its name, then its aliases: every name under which the type is known.</summary>
    internal static IEnumerable<string> AllOf(Type type) => [Of(type), .. AliasesOf(type)];

    /// <summary>What is wrong with the name attributes of <paramref name="type"/>, if anything.</summary>
    internal static IEnumerable<string> ProblemsOf(Type type)
    {
        var isEvent = typeof(IEvent).IsAssignableFrom(type);
        var isHandler = EventRegistry.EventsHandledBy(type).Any();
        var eventName = type.GetCustomAttribute<EventNameAttribute>(inherit: false);
        var handlerName = type.GetCustomAttribute<EventHandlerNameAttribute>(inherit: false);

        if (eventName is not null && !isEvent)
        {
            yield return isHandler
                ? $"{type.FullName} is an event handler: name it with [EventHandlerName] instead of [EventName]."
                : $"{type.FullName} has [EventName], but is not an event: implement IEvent.";
        }

        if (handlerName is not null && !isHandler)
        {
            yield return isEvent
                ? $"{type.FullName} is an event: name it with [EventName] instead of [EventHandlerName]."
                : $"{type.FullName} has [EventHandlerName], but is not an event handler: implement IEventHandler<TEvent>.";
        }

        // Only the names of the attributes the type has: a missing attribute is no empty name.
        var chosen = new List<string?>();
        if (eventName is not null)
        {
            chosen.Add(eventName.Name);
            chosen.AddRange(eventName.Aliases);
        }

        if (handlerName is not null)
        {
            chosen.Add(handlerName.Name);
            chosen.AddRange(handlerName.Aliases);
        }

        foreach (var name in chosen)
        {
            if (Problem(name) is { } problem)
            {
                yield return $"{type.FullName}: the name \"{name}\" {problem}.";
            }
        }
    }

    private static string? Problem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "is empty";
        if (Encoding.UTF8.GetByteCount(name) > MaxBytes) return $"is longer than {MaxBytes} bytes, the most RabbitMQ allows";
        if (name.AsSpan().IndexOfAny('*', '#') >= 0) return "has * or #, which RabbitMQ reads as a wildcard";
        return null;
    }

    private static KnownNames Read(Type type)
    {
        if (typeof(IEvent).IsAssignableFrom(type) && type.GetCustomAttribute<EventNameAttribute>(inherit: false) is { } eventName)
        {
            return new(eventName.Name, eventName.Aliases);
        }

        if (EventRegistry.EventsHandledBy(type).Any() && type.GetCustomAttribute<EventHandlerNameAttribute>(inherit: false) is { } handlerName)
        {
            return new(handlerName.Name, handlerName.Aliases);
        }

        return new(type.FullName ?? throw new ArgumentException($"{type} has no full name.", nameof(type)), []);
    }

    private sealed record KnownNames(string Name, IReadOnlyList<string> Aliases)
    {
        public IReadOnlyList<string> Aliases { get; } = [.. Aliases.Where(alias => alias != Name).Distinct(StringComparer.Ordinal)];
    }
}
