using Microsoft.CodeAnalysis;

namespace Net.Dispatcher.Analyzers;

/// <summary>Who handles what in one project, found in one walk over its types.</summary>
internal sealed class FeatureMap
{
    private readonly Dictionary<ISymbol, List<(INamedTypeSymbol Handler, INamedTypeSymbol Contract)>> handlers = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ISymbol> handledEvents = new(SymbolEqualityComparer.Default);

    private FeatureMap()
    {
    }

    /// <summary>Whether the project has an authorization provider of its own: its Requests then need no attribute.</summary>
    public bool HasAuthorizationProvider { get; private set; }

    public static FeatureMap Of(IAssemblySymbol assembly, DispatcherTypes known, CancellationToken cancellationToken)
    {
        var map = new FeatureMap();
        var waiting = new Stack<INamespaceOrTypeSymbol>();
        waiting.Push(assembly.GlobalNamespace);
        while (waiting.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = waiting.Pop();
            foreach (var member in current.GetMembers().OfType<INamespaceOrTypeSymbol>())
            {
                waiting.Push(member);
            }

            if (current is INamedTypeSymbol type && DispatcherTypes.IsConcrete(type))
            {
                map.Add(type, known);
            }
        }

        return map;
    }

    public IReadOnlyList<(INamedTypeSymbol Handler, INamedTypeSymbol Contract)> HandlersOf(INamedTypeSymbol request) =>
        handlers.TryGetValue(request, out var found) ? found : [];

    public bool IsHandled(INamedTypeSymbol @event) => handledEvents.Contains(@event);

    private void Add(INamedTypeSymbol type, DispatcherTypes known)
    {
        foreach (var contract in type.AllInterfaces)
        {
            if (known.IsHandlerContract(contract))
            {
                var request = contract.TypeArguments[0];
                if (!handlers.TryGetValue(request, out var found))
                {
                    handlers.Add(request, found = []);
                }

                found.Add((type, contract));
            }
            else if (known.IsEventHandlerContract(contract))
            {
                handledEvents.Add(contract.TypeArguments[0]);
            }
            else if (SymbolEqualityComparer.Default.Equals(contract, known.AuthorizationProvider))
            {
                HasAuthorizationProvider = true;
            }
        }
    }
}
