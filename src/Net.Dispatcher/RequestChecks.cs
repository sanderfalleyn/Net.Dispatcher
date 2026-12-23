using Microsoft.Extensions.DependencyInjection;

namespace Net.Dispatcher;

/// <summary>
/// The validators and authorizers of the app, registered for every Request they can check. The service provider finds only
/// the exact type, so one for an interface or a base class of Requests is registered for each of those Requests: an
/// authorizer that quietly never runs would let everyone through.
/// </summary>
internal sealed record RequestChecks(IReadOnlyList<ServiceDescriptor> Services, IReadOnlyList<string> Problems)
{
    /// <param name="types">The classes and structs of the app, open generic ones included.</param>
    public static RequestChecks Of(IReadOnlyCollection<Type> types)
    {
        var requests = types.Where(RequestShape.IsRequest).ToList();
        var services = new List<ServiceDescriptor>();
        var problems = new List<string>();
        foreach (var type in types)
        {
            foreach (var contract in type.GetInterfaces().Where(IsCheck))
            {
                var definition = contract.GetGenericTypeDefinition();
                var checkedType = contract.GetGenericArguments()[0];
                if (type.IsGenericTypeDefinition)
                {
                    AddOpenGeneric(type, definition, checkedType, services, problems);
                    continue;
                }

                services.Add(ServiceDescriptor.Scoped(contract, type));

                // Most Requests are sealed records: nothing derives from those.
                if (checkedType.IsSealed) continue;

                foreach (var request in requests.Where(request => request != checkedType && checkedType.IsAssignableFrom(request)))
                {
                    if (request.IsValueType)
                    {
                        problems.Add($"{RequestNames.Of(type)} checks every {RequestNames.Of(checkedType)}, but cannot check {RequestNames.Of(request)}, because that is a struct: make it a class or a record.");
                    }
                    else
                    {
                        services.Add(ServiceDescriptor.Scoped(definition.MakeGenericType(request), type));
                    }
                }
            }
        }

        return new RequestChecks(services, problems);
    }

    private static void AddOpenGeneric(Type type, Type definition, Type checkedType, List<ServiceDescriptor> services, List<string> problems)
    {
        // The service provider leaves it out for a Request that does not meet its constraints.
        if (type.GetGenericArguments() is [var parameter] && parameter == checkedType)
        {
            services.Add(ServiceDescriptor.Scoped(definition, type));
        }
        else
        {
            problems.Add($"{RequestNames.Of(type)} is generic in a way that the Dispatcher cannot fill in. A generic validator or authorizer has one type parameter, the Request: class Check<TRequest> : {definition.Name[..definition.Name.IndexOf('`', StringComparison.Ordinal)]}<TRequest>.");
        }
    }

    private static bool IsCheck(Type contract) =>
        contract.IsGenericType && contract.GetGenericTypeDefinition() is var definition
        && (definition == typeof(IRequestValidator<>) || definition == typeof(IRequestAuthorizer<>));
}
