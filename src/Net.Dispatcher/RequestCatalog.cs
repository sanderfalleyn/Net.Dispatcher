namespace Net.Dispatcher;

/// <summary>
/// The startup checks: every Request has exactly one Handler of the right kind, and states its authorization unless a
/// provider of the app's own authorizes instead of the attributes.
/// </summary>
internal static class RequestCatalog
{
    private static readonly HashSet<Type> handlerContracts =
    [
        typeof(IRequestHandler<,>),
        typeof(ICommandHandler<,>),
        typeof(ICommandHandler<>),
    ];

    public static IReadOnlyList<string> FindProblems(IReadOnlyCollection<Type> types, bool attributesAuthorize = true)
    {
        // By Request: comparing every Request with every Handler would cost a large app more and more of its start.
        var handlersByRequest = types
            .SelectMany(type => type.GetInterfaces()
                .Where(contract => contract.IsGenericType && handlerContracts.Contains(contract.GetGenericTypeDefinition()))
                .Select(contract => (Contract: contract, Implementation: type)))
            .ToLookup(handler => handler.Contract.GetGenericArguments()[0]);

        var problems = new List<string>();
        foreach (var requestType in types.Where(RequestShape.IsRequest))
        {
            var name = RequestNames.Of(requestType);
            var shape = RequestShape.Of(requestType);
            if (shape is null)
            {
                problems.Add($"{name} implements IRequest<> more than once.");
                continue;
            }

            var expected = shape.HandlerContract(requestType);
            var handlers = handlersByRequest[requestType].ToList();
            var matching = handlers.Where(handler => handler.Contract == expected).ToList();
            var wrongKind = handlers.Where(handler => handler.Contract != expected).ToList();

            if (matching is [])
            {
                var found = wrongKind is [] ? "" : $" Found {string.Join(", ", wrongKind.Select(handler => $"{handler.Implementation.Name} : {Describe(handler.Contract)}"))} instead.";
                problems.Add($"{name} has no Handler. Expected a class implementing {Describe(expected)}.{found}");
            }

            if (matching is [_, _, ..])
            {
                problems.Add($"{name} has {matching.Count} Handlers ({string.Join(", ", matching.Select(handler => handler.Implementation.FullName))}); it needs exactly one.");
            }

            if (!shape.IsCommand && typeof(IIdempotentCommand).IsAssignableFrom(requestType))
            {
                problems.Add($"{name} implements IIdempotentCommand, but is not a Command: a Request that only reads can be repeated anyway.");
            }

            if (shape.IsCommand && typeof(ICachedRequest).IsAssignableFrom(requestType))
            {
                problems.Add($"{name} implements ICachedRequest, but is a Command: only the Response of a Request that reads can be cached.");
            }

            if (attributesAuthorize && AuthorizationRules.Of(requestType) is { IsDeclared: false })
            {
                problems.Add($"{name} has neither [Authorize] nor [AllowAnonymous]; every Request states who may send it.");
            }
        }

        return problems;
    }

    private static string Describe(Type contract) =>
        $"{contract.Name[..contract.Name.IndexOf('`', StringComparison.Ordinal)]}<{string.Join(", ", contract.GetGenericArguments().Select(RequestNames.Of))}>";
}
