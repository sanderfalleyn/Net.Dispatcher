namespace Net.Dispatcher;

internal enum RequestKind
{
    Read,
    Command,
    CommandWithoutResponse,
}

/// <summary>What kind of Request a type is, and which Handler interface must carry it out.</summary>
internal sealed record RequestShape(RequestKind Kind, Type ResponseType)
{
    public bool IsCommand => Kind is RequestKind.Command or RequestKind.CommandWithoutResponse;

    /// <summary>Returns null when <paramref name="type"/> does not implement <see cref="IRequest{TResponse}"/> exactly once.</summary>
    public static RequestShape? Of(Type type)
    {
        var responseTypes = type.GetInterfaces()
            .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IRequest<>))
            .Select(contract => contract.GetGenericArguments()[0])
            .ToList();

        if (responseTypes is not [var responseType]) return null;
        if (typeof(ICommand).IsAssignableFrom(type)) return new(RequestKind.CommandWithoutResponse, typeof(NoResponse));
        if (typeof(ICommand<>).MakeGenericType(responseType).IsAssignableFrom(type)) return new(RequestKind.Command, responseType);
        return new(RequestKind.Read, responseType);
    }

    public static bool IsRequest(Type type) =>
        type is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false }
        && type.GetInterfaces().Any(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IRequest<>));

    public Type HandlerContract(Type requestType) => Kind switch
    {
        RequestKind.Read => typeof(IRequestHandler<,>).MakeGenericType(requestType, ResponseType),
        RequestKind.Command => typeof(ICommandHandler<,>).MakeGenericType(requestType, ResponseType),
        RequestKind.CommandWithoutResponse => typeof(ICommandHandler<>).MakeGenericType(requestType),
        _ => throw new InvalidOperationException($"Unknown request kind {Kind}."),
    };
}

internal static class RequestNames
{
    /// <summary>"CreateTodo.Command" rather than "CreateTodo+Command".</summary>
    public static string Of(Type type) =>
        type.DeclaringType is { } feature ? $"{feature.Name}.{type.Name}" : type.Name;
}
