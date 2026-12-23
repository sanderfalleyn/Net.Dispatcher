using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Steps;

namespace Net.Dispatcher.Http;

/// <summary>How AddDispatcher was configured, for the endpoints.</summary>
internal sealed record DispatcherMode(bool UsesRequestScope, bool AttributesAuthorize);

/// <summary>The delegates behind MapGet, MapPost, MapPut, MapPatch and MapDelete.</summary>
internal abstract class RequestEndpoint
{
    /// <summary>ASP.NET Core binds the properties to the route and the query string.</summary>
    public abstract Delegate FromParameters { get; }

    /// <summary>The JSON body, with the route parameters over it: see <see cref="RequestBinding"/>.</summary>
    public abstract Delegate FromBody { get; }
}

internal sealed class RequestEndpoint<TRequest, TResponse> : RequestEndpoint
    where TRequest : IRequest<TResponse>
{
    private static readonly bool isCommand = RequestShape.Of(typeof(TRequest)) is { IsCommand: true };

    public override Delegate FromParameters { get; } = Task<IResult> ([AsParameters] TRequest request, HttpContext context) => SendAsync(request, context);

    public override Delegate FromBody { get; } = async Task<IResult> (HttpContext context) =>
    {
        var (request, problem) = await RequestBinding.ReadAsync<TRequest>(context);
        return problem ?? await SendAsync(request!, context);
    };

    private static async Task<IResult> SendAsync(TRequest request, HttpContext context)
    {
        if (isCommand && context.Request.Headers["Idempotency-Key"].ToString() is { Length: > 0 } key)
        {
            context.RequestServices.GetRequiredService<IdempotencyContext>().HeaderKey = key;
        }

        var response = await context.RequestServices.GetRequiredService<IDispatcher>().SendAsync(request, context.RequestAborted);
        return typeof(TResponse) == typeof(NoResponse) ? TypedResults.NoContent() : TypedResults.Ok(response);
    }
}
