using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Http;

namespace Net.Dispatcher;

/// <summary>
/// Maps a Request to an endpoint of a Web API in one line, such as <c>app.MapPost&lt;CreateTodo.Command&gt;("/todos")</c>.
/// The endpoint reads the Request, sends it through the Dispatcher, and answers 200 with its Response, or 204 without one.
/// </summary>
/// <remarks>
/// It needs <see cref="DispatcherOptions.UseRequestScope"/>, and AddDispatcherProblemDetails with
/// <c>app.UseExceptionHandler()</c> for the answers to a rejected Request. OpenAPI describes all of them.
/// </remarks>
public static class DispatcherEndpointRouteBuilderExtensions
{
    /// <summary>Sends a Request that only reads; its properties come from the route and the query string.</summary>
    /// <typeparam name="TRequest">The Request.</typeparam>
    /// <param name="endpoints">The app, or a group of endpoints.</param>
    /// <param name="pattern">The route, such as <c>/todos/{id}</c>.</param>
    /// <returns>A builder to change the endpoint.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="TRequest"/> is a Command, or the Dispatcher runs without UseRequestScope.</exception>
    public static RouteHandlerBuilder MapGet<TRequest>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern)
        where TRequest : notnull =>
        Map(endpoints, pattern, HttpMethods.Get, typeof(TRequest));

    /// <summary>
    /// Sends a Command, or a Request that reads with more than fits in a query string, from the JSON body. A property with
    /// the name of a route parameter comes from the route instead.
    /// </summary>
    /// <typeparam name="TRequest">The Request.</typeparam>
    /// <param name="endpoints">The app, or a group of endpoints.</param>
    /// <param name="pattern">The route, such as <c>/todos</c>.</param>
    /// <returns>A builder to change the endpoint.</returns>
    /// <exception cref="InvalidOperationException">The Dispatcher runs without UseRequestScope.</exception>
    public static RouteHandlerBuilder MapPost<TRequest>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern)
        where TRequest : notnull =>
        Map(endpoints, pattern, HttpMethods.Post, typeof(TRequest));

    /// <summary>Sends a Command from the JSON body. A property with the name of a route parameter comes from the route instead.</summary>
    /// <typeparam name="TCommand">The Command.</typeparam>
    /// <param name="endpoints">The app, or a group of endpoints.</param>
    /// <param name="pattern">The route, such as <c>/todos/{id}</c>.</param>
    /// <returns>A builder to change the endpoint.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="TCommand"/> is not a Command, or the Dispatcher runs without UseRequestScope.</exception>
    public static RouteHandlerBuilder MapPut<TCommand>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern)
        where TCommand : notnull =>
        Map(endpoints, pattern, HttpMethods.Put, typeof(TCommand));

    /// <summary>Sends a Command from the JSON body. A property with the name of a route parameter comes from the route instead.</summary>
    /// <typeparam name="TCommand">The Command.</typeparam>
    /// <param name="endpoints">The app, or a group of endpoints.</param>
    /// <param name="pattern">The route, such as <c>/todos/{id}/title</c>.</param>
    /// <returns>A builder to change the endpoint.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="TCommand"/> is not a Command, or the Dispatcher runs without UseRequestScope.</exception>
    public static RouteHandlerBuilder MapPatch<TCommand>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern)
        where TCommand : notnull =>
        Map(endpoints, pattern, HttpMethods.Patch, typeof(TCommand));

    /// <summary>Sends a Command; its properties come from the route and the query string.</summary>
    /// <typeparam name="TCommand">The Command.</typeparam>
    /// <param name="endpoints">The app, or a group of endpoints.</param>
    /// <param name="pattern">The route, such as <c>/todos/{id}</c>.</param>
    /// <returns>A builder to change the endpoint.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="TCommand"/> is not a Command, or the Dispatcher runs without UseRequestScope.</exception>
    public static RouteHandlerBuilder MapDelete<TCommand>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern)
        where TCommand : notnull =>
        Map(endpoints, pattern, HttpMethods.Delete, typeof(TCommand));

    private static RouteHandlerBuilder Map(IEndpointRouteBuilder endpoints, string pattern, string method, Type requestType)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(pattern);

        var name = RequestNames.Of(requestType);
        var shape = RequestShape.Of(requestType) ?? throw new InvalidOperationException($"{name} is not a Request: it must implement IRequest<TResponse> exactly once.");
        if (method == HttpMethods.Get && shape.IsCommand) throw new InvalidOperationException($"{name} is a Command, and a GET must not change anything: map it with MapPost, MapPut, MapPatch or MapDelete.");
        if (method != HttpMethods.Get && method != HttpMethods.Post && !shape.IsCommand) throw new InvalidOperationException($"{name} only reads: map it with MapGet, or with MapPost to send it in a body.");

        var mode = endpoints.ServiceProvider.GetService<DispatcherMode>() ?? throw new InvalidOperationException("The Dispatcher is not registered: call AddDispatcher first.");
        if (!mode.UsesRequestScope) throw new InvalidOperationException($"The endpoint of {name} needs the user and the scope of its HTTP request: call options.UseRequestScope() in AddDispatcher.");

        var hasBody = method != HttpMethods.Get && method != HttpMethods.Delete;
        var endpoint = (RequestEndpoint)Activator.CreateInstance(typeof(RequestEndpoint<,>).MakeGenericType(requestType, shape.ResponseType))!;
        var builder = endpoints.MapMethods(pattern, [method], hasBody ? endpoint.FromBody : endpoint.FromParameters);
        if (hasBody)
        {
            builder.Add(endpointBuilder => RequestBinding.AddTo(endpointBuilder, requestType));
        }

        Describe(builder, shape, RequireUser(builder, endpoints.ServiceProvider, mode, requestType));
        return builder;
    }

    // Lets the authorization middleware challenge an anonymous user, and use the schemes of [Authorize]. Its policies and
    // roles stay with the Dispatcher, which checks them with the Request as the resource.
    private static bool RequireUser(RouteHandlerBuilder builder, IServiceProvider services, DispatcherMode mode, Type requestType)
    {
        var hasAuthorizer = services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IRequestAuthorizer<>).MakeGenericType(requestType));
        if (!mode.AttributesAuthorize) return true;

        var rules = AuthorizationRules.Of(requestType);
        if (rules.AllowAnonymous)
        {
            builder.AllowAnonymous();
            return hasAuthorizer;
        }

        if (rules.Authorize is not [] && services.GetService<IAuthenticationSchemeProvider>() is not null)
        {
            builder.WithMetadata(new AuthorizationPolicyBuilder(SchemesOf(rules, services)).RequireAuthenticatedUser().Build());
        }

        return true;
    }

    // Those of the attributes, and those of the policies they stand for, the default policy included.
    private static string[] SchemesOf(AuthorizationRules rules, IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var policyProvider = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();

        // Endpoints are mapped while the app starts, and not asynchronously: nothing else waits for this thread.
        var policy = AuthorizationPolicy.CombineAsync(policyProvider, rules.Authorize).GetAwaiter().GetResult();
        return [.. policy?.AuthenticationSchemes ?? []];
    }

    private static void Describe(RouteHandlerBuilder builder, RequestShape shape, bool mayRefuse)
    {
        if (shape.Kind is RequestKind.CommandWithoutResponse)
        {
            builder.Produces(StatusCodes.Status204NoContent);
        }
        else
        {
            builder.Produces(StatusCodes.Status200OK, shape.ResponseType);
        }

        builder.ProducesValidationProblem();
        if (mayRefuse)
        {
            builder.ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        }

        builder.ProducesProblem(StatusCodes.Status404NotFound);
        if (shape.IsCommand)
        {
            builder.ProducesProblem(StatusCodes.Status409Conflict);
        }
    }
}
