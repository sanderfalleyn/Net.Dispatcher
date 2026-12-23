using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Net.Dispatcher.Http;

/// <summary>A property of a Request that comes from a parameter of the route.</summary>
internal sealed record RouteProperty(string RouteName, string JsonName, PropertyInfo Property);

/// <summary>
/// Where the endpoint of a Request with a body finds its properties: metadata of the endpoint. The route wins from the
/// body, so <c>PUT /todos/5</c> never changes another todo.
/// </summary>
internal sealed record RequestBinding(IReadOnlyList<RouteProperty> FromRoute, bool HasBody)
{
    private static readonly JsonNodeOptions ignoreCase = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Runs when the endpoint is built, with the route of its groups included.</summary>
    public static void AddTo(EndpointBuilder endpoint, Type requestType)
    {
        var routeNames = ((RouteEndpointBuilder)endpoint).RoutePattern.Parameters.Select(parameter => parameter.Name).ToList();
        var contract = JsonOptionsOf(endpoint.ApplicationServices).GetTypeInfo(requestType);
        var properties = contract.Properties.Where(property => property.Set is not null || property.AssociatedParameter is not null).ToList();

        var fromRoute = new List<RouteProperty>();
        foreach (var property in properties)
        {
            if (property.AttributeProvider is PropertyInfo member && routeNames.Find(name => name.Equals(member.Name, StringComparison.OrdinalIgnoreCase)) is { } routeName)
            {
                fromRoute.Add(new RouteProperty(routeName, property.Name, member));
                endpoint.Metadata.Add(new RouteParameterMetadata(routeName, member));
            }
        }

        // A Request with a JSON converter of its own has no properties to look at.
        var hasBody = contract.Kind is not JsonTypeInfoKind.Object || properties.Count > fromRoute.Count;
        endpoint.Metadata.Add(new RequestBinding(fromRoute, hasBody));
        if (hasBody)
        {
            endpoint.Metadata.Add(new AcceptsMetadata(["application/json"], requestType));
        }
    }

    public static async Task<(TRequest? Request, IResult? Problem)> ReadAsync<TRequest>(HttpContext context)
    {
        var binding = context.GetEndpoint()?.Metadata.GetMetadata<RequestBinding>() ?? new RequestBinding([], HasBody: true);
        var options = JsonOptionsOf(context.RequestServices);
        if (binding.HasBody && !context.Request.HasJsonContentType()) return (default, Problem("The body must be JSON, with the content type application/json.", StatusCodes.Status415UnsupportedMediaType));

        try
        {
            var request = binding.FromRoute is [] && binding.HasBody
                ? await context.Request.ReadFromJsonAsync<TRequest>(options, context.RequestAborted)
                : (await binding.ReadPropertiesAsync(context, options)).Deserialize<TRequest>(options);
            return request is null ? (default, Problem("The body is empty.")) : (request, null);
        }
        catch (JsonException exception)
        {
            // Its message names .NET types: only the place goes into the response.
            return (default, Problem(exception.Path is { Length: > 1 } path ? $"The value of {path} is missing or not valid." : "The body is not the JSON object that was expected."));
        }
        catch (BadHttpRequestException exception)
        {
            // Such as a body that is too large: the server says which status fits.
            return (default, Problem(exception.Message, exception.StatusCode));
        }
    }

    private async Task<JsonObject> ReadPropertiesAsync(HttpContext context, JsonSerializerOptions options)
    {
        var properties = new JsonObject(ignoreCase);
        if (HasBody)
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(options, context.RequestAborted);
            if (body.ValueKind is not JsonValueKind.Object) throw new JsonException();

            foreach (var property in body.EnumerateObject())
            {
                properties[property.Name] = property.Value.Deserialize<JsonNode>();
            }
        }

        foreach (var property in FromRoute)
        {
            if (context.Request.RouteValues.TryGetValue(property.RouteName, out var value) && value is string text)
            {
                // Remove first: the body may spell the name in another case.
                properties.Remove(property.JsonName);
                properties[property.JsonName] = ToJson(property.JsonName, text, property.Property.PropertyType, options);
            }
        }

        return properties;
    }

    private static JsonNode? ToJson(string name, string text, Type type, JsonSerializerOptions options)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;

        // JSON has a string of its own for these, which keeps the time zone.
        if (target == typeof(string) || target == typeof(DateTime) || target == typeof(DateTimeOffset)) return JsonValue.Create(text);

        var converter = TypeDescriptor.GetConverter(target);
        if (!converter.CanConvertFrom(typeof(string))) return JsonValue.Create(text);

        try
        {
            return JsonSerializer.SerializeToNode(converter.ConvertFromInvariantString(text), target, options);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or OverflowException or NotSupportedException)
        {
            // Not a value of this type.
            throw new JsonException(message: null, path: $"$.{name}", lineNumber: null, bytePositionInLine: null, exception);
        }
    }

    private static IResult Problem(string detail, int status = StatusCodes.Status400BadRequest) => TypedResults.Problem(detail, statusCode: status);

    private static JsonSerializerOptions JsonOptionsOf(IServiceProvider services) => services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
}

/// <summary>Tells the API description, and so OpenAPI, about a route parameter that the endpoint reads by itself.</summary>
internal sealed class RouteParameterMetadata(string routeName, PropertyInfo property) : IParameterBindingMetadata
{
    public string Name => routeName;

    public bool HasTryParse => property.PropertyType != typeof(string);

    public bool HasBindAsync => false;

    public ParameterInfo ParameterInfo { get; } = new PropertyParameter(routeName, property);

    public bool IsOptional => false;

    /// <summary>A property that poses as a parameter, as ASP.NET Core does for [AsParameters].</summary>
    private sealed class PropertyParameter : ParameterInfo
    {
        private readonly PropertyInfo property;

        public PropertyParameter(string name, PropertyInfo property)
        {
            this.property = property;
            NameImpl = name;
            ClassImpl = property.PropertyType;
            MemberImpl = property;
        }

        public override bool HasDefaultValue => false;

        public override object? DefaultValue => null;

        public override object? RawDefaultValue => null;

        public override object[] GetCustomAttributes(bool inherit) => property.GetCustomAttributes(inherit);

        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => property.GetCustomAttributes(attributeType, inherit);

        public override IList<CustomAttributeData> GetCustomAttributesData() => property.GetCustomAttributesData();

        public override bool IsDefined(Type attributeType, bool inherit) => property.IsDefined(attributeType, inherit);
    }
}
