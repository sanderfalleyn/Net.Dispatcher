using Microsoft.CodeAnalysis;

namespace Net.Dispatcher.Analyzers;

/// <summary>The types of Net.Dispatcher and ASP.NET Core that the rules are about, as a compilation sees them.</summary>
internal sealed class DispatcherTypes
{
    private readonly INamedTypeSymbol request;
    private readonly INamedTypeSymbol? command;
    private readonly INamedTypeSymbol? commandWithoutResponse;
    private readonly INamedTypeSymbol? readHandler;
    private readonly INamedTypeSymbol? commandHandler;
    private readonly INamedTypeSymbol? commandWithoutResponseHandler;
    private readonly INamedTypeSymbol? eventHandler;
    private readonly INamedTypeSymbol? validator;
    private readonly INamedTypeSymbol? fluentValidator;
    private readonly INamedTypeSymbol? authorizer;
    private readonly INamedTypeSymbol? authorizeData;
    private readonly INamedTypeSymbol? allowAnonymous;
    private readonly INamedTypeSymbol? requirementData;

    private DispatcherTypes(Compilation compilation, INamedTypeSymbol request)
    {
        this.request = request;
        command = compilation.GetTypeByMetadataName("Net.Dispatcher.ICommand`1");
        commandWithoutResponse = compilation.GetTypeByMetadataName("Net.Dispatcher.ICommand");
        readHandler = compilation.GetTypeByMetadataName("Net.Dispatcher.IRequestHandler`2");
        commandHandler = compilation.GetTypeByMetadataName("Net.Dispatcher.ICommandHandler`2");
        commandWithoutResponseHandler = compilation.GetTypeByMetadataName("Net.Dispatcher.ICommandHandler`1");
        eventHandler = compilation.GetTypeByMetadataName("Net.Dispatcher.IEventHandler`1");
        validator = compilation.GetTypeByMetadataName("Net.Dispatcher.IRequestValidator`1");
        fluentValidator = compilation.GetTypeByMetadataName("FluentValidation.IValidator`1");
        authorizer = compilation.GetTypeByMetadataName("Net.Dispatcher.IRequestAuthorizer`1");
        authorizeData = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Authorization.IAuthorizeData");
        allowAnonymous = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Authorization.IAllowAnonymous");
        requirementData = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Authorization.IAuthorizationRequirementData");
        Event = compilation.GetTypeByMetadataName("Net.Dispatcher.IEvent");
        Dispatcher = compilation.GetTypeByMetadataName("Net.Dispatcher.IDispatcher");
        AuthorizationProvider = compilation.GetTypeByMetadataName("Net.Dispatcher.IAuthorizationProvider");
    }

    public INamedTypeSymbol? Event { get; }

    public INamedTypeSymbol? Dispatcher { get; }

    public INamedTypeSymbol? AuthorizationProvider { get; }

    /// <summary>Null when the compilation does not reference Net.Dispatcher.</summary>
    public static DispatcherTypes? Of(Compilation compilation) =>
        compilation.GetTypeByMetadataName("Net.Dispatcher.IRequest`1") is { } request ? new DispatcherTypes(compilation, request) : null;

    /// <summary>A class or struct that can exist at run time: what AddDispatcher looks at.</summary>
    public static bool IsConcrete(INamedTypeSymbol type)
    {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsAbstract) return false;

        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.TypeParameters.Length > 0) return false;
        }

        return true;
    }

    /// <summary>The Handler interface that must carry out <paramref name="type"/>; null when it is not exactly one Request.</summary>
    public INamedTypeSymbol? HandlerContractOf(INamedTypeSymbol type)
    {
        var requests = type.AllInterfaces.Where(contract => Is(contract, request)).ToList();
        if (requests.Count is not 1) return null;

        var response = requests[0].TypeArguments[0];
        if (type.AllInterfaces.Any(contract => Is(contract, commandWithoutResponse))) return commandWithoutResponseHandler?.Construct(type);
        if (type.AllInterfaces.Any(contract => Is(contract, command))) return commandHandler?.Construct(type, response);
        return readHandler?.Construct(type, response);
    }

    public bool IsHandlerContract(INamedTypeSymbol contract) =>
        Is(contract, readHandler) || Is(contract, commandHandler) || Is(contract, commandWithoutResponseHandler);

    public bool IsEventHandlerContract(INamedTypeSymbol contract) => Is(contract, eventHandler);

    /// <summary>Whether the Dispatcher runs a class with this interface while it handles something.</summary>
    public bool RunsInsideTheDispatcher(INamedTypeSymbol contract) =>
        IsHandlerContract(contract) || IsEventHandlerContract(contract) || Is(contract, validator) || Is(contract, authorizer)
        || (Is(contract, fluentValidator) && contract.TypeArguments[0] is INamedTypeSymbol validated && HandlerContractOf(validated) is not null);

    public bool StatesAuthorization(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var contracts = current.GetAttributes().SelectMany(attribute => attribute.AttributeClass?.AllInterfaces.AsEnumerable() ?? []);
            if (contracts.Any(contract => Is(contract, authorizeData) || Is(contract, allowAnonymous) || Is(contract, requirementData))) return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a Handler of the Request that <paramref name="expected"/> names has the interface it needs. The Response is
    /// not compared, since C# does that: here, (int Id, string Name) and (int, string) would look like two types.
    /// </summary>
    public static bool Fits(INamedTypeSymbol contract, INamedTypeSymbol expected) => Is(contract, expected.OriginalDefinition);

    private static bool Is(INamedTypeSymbol contract, INamedTypeSymbol? definition) =>
        definition is not null && SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, definition);
}
