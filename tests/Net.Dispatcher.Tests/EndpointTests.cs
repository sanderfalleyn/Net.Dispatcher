using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.EndpointTestFeatures;

namespace Net.Dispatcher.Tests;

public sealed class EndpointTests
{
    private static readonly Guid id = Guid.Parse("7b0a3b0e-6a53-4c4e-9a43-0f2f5b1c0c11");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_get_reads_the_request_from_the_route_and_the_query_string()
    {
        await using var app = await StartAsync();

        var response = await app.Client.GetFromJsonAsync<GetItem.Response>($"/items/{id}?filter=new", CancellationToken);

        response.Should().Be(new GetItem.Response(id, "new"));
    }

    [Fact]
    public async Task A_post_reads_the_command_from_the_body()
    {
        await using var app = await StartAsync();

        var response = await app.Client.PostAsJsonAsync("/items", new { title = "Milk", quantity = 2 }, CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<AddItem.Response>(CancellationToken)).Should().Be(new AddItem.Response("Milk", 2, 1));
    }

    [Theory]
    [InlineData("""{"title":"Bread"}""")]
    [InlineData("""{"id":"00000000-0000-0000-0000-000000000001","title":"Bread"}""")]
    [InlineData("""{"ID":"00000000-0000-0000-0000-000000000001","Title":"Bread"}""")]
    public async Task The_route_wins_from_the_body(string body)
    {
        await using var app = await StartAsync();

        var response = await app.Client.PutAsync($"/items/{id}/title", Json(body), CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RenameItem.Command>(CancellationToken)).Should().Be(new RenameItem.Command(id, "Bread"));
    }

    [Fact]
    public async Task A_command_that_is_in_the_route_completely_needs_no_body()
    {
        await using var app = await StartAsync();

        var response = await app.Client.PostAsync("/shelves/blue/3/2026-12-24T08:00:00Z", content: null, CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var moved = app.Services.GetRequiredService<Counter>().Moved!;
        moved.Color.Should().Be(Color.Blue);
        moved.Position.Should().Be(3);
        moved.At.Should().Be(new DateTime(2026, 12, 24, 8, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task A_delete_answers_204_or_404()
    {
        await using var app = await StartAsync();

        var removed = await app.Client.DeleteAsync($"/items/{id}", CancellationToken);
        var missing = await app.Client.DeleteAsync($"/items/{Guid.Empty}", CancellationToken);

        removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_invalid_command_answers_400_with_the_errors_per_field()
    {
        await using var app = await StartAsync();

        var response = await app.Client.PostAsJsonAsync("/items", new { title = "", quantity = 2 }, CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        problem.GetProperty("errors").GetProperty("Title")[0].GetString().Should().Be("Title is required.");
    }

    [Theory]
    [InlineData("/items", """{"title":"Milk","quantity":"many"}""", "The value of $.quantity is missing or not valid.")]
    [InlineData("/items", "not json", "The body is not the JSON object that was expected.")]
    [InlineData("/items", "null", "The body is empty.")]
    [InlineData("/shelves/green/3/2026-12-24", "", "The value of $.color is missing or not valid.")]
    public async Task What_cannot_be_read_answers_400_without_the_names_of_types(string path, string body, string detail)
    {
        await using var app = await StartAsync();

        var response = await app.Client.PostAsync(path, body is "" ? null : Json(body), CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("detail").GetString().Should().Be(detail);
    }

    [Fact]
    public async Task A_body_that_is_not_json_answers_415()
    {
        await using var app = await StartAsync();

        var response = await app.Client.PostAsync("/items", new StringContent("title=Milk", Encoding.UTF8, "text/plain"), CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task A_missing_body_answers_415_and_one_that_is_too_large_413()
    {
        await using var app = await StartAsync();

        var missing = await app.Client.PostAsync("/items", content: null, CancellationToken);
        var large = await app.Client.PostAsync("/small-items", Json("""{"title":"A title that is far too long","quantity":2}"""), CancellationToken);

        missing.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        large.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task An_endpoint_uses_the_schemes_of_the_policies_too()
    {
        await using var app = WebApp.Build(typeof(EndpointTestFeatures), dispatcher =>
        {
            Choose(dispatcher);
            dispatcher.Services.AddAuthorization(options => options.DefaultPolicy = new AuthorizationPolicyBuilder("Bearer", "Cookies").RequireAuthenticatedUser().Build());
        });

        app.MapGet<GetOwnItem.Request>("/owners/{owner}/item");

        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).Should().ContainSingle().Subject;
        endpoint.Metadata.GetRequiredMetadata<AuthorizationPolicy>().AuthenticationSchemes.Should().BeEquivalentTo("Bearer", "Cookies");
    }

    [Fact]
    public async Task An_anonymous_user_is_challenged_and_the_dispatcher_decides_about_the_others()
    {
        await using var app = await StartAsync();

        var anonymous = await app.Client.GetAsync("/owners/ann/item", CancellationToken);
        var other = await GetAsAsync(app, "bob", "/owners/ann/item");
        var owner = await GetAsAsync(app, "ann", "/owners/ann/item");

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        anonymous.Headers.WwwAuthenticate.Should().ContainSingle().Which.Scheme.Should().Be(HeaderAuthentication.Scheme);
        other.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        owner.StatusCode.Should().Be(HttpStatusCode.OK);
        (await owner.Content.ReadFromJsonAsync<string>(CancellationToken)).Should().Be("the item of ann");
    }

    [Fact]
    public async Task The_header_idempotency_key_makes_a_command_run_once()
    {
        await using var app = await StartAsync();

        var first = await PostWithKeyAsync(app, new { title = "Milk", quantity = 2 });
        var second = await PostWithKeyAsync(app, new { title = "Milk", quantity = 2 });
        var other = await PostWithKeyAsync(app, new { title = "Bread", quantity = 1 });

        (await second.Content.ReadAsStringAsync(CancellationToken)).Should().Be(await first.Content.ReadAsStringAsync(CancellationToken));
        app.Services.GetRequiredService<Counter>().Count.Should().Be(1);
        other.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task The_api_description_knows_the_parameters_the_body_and_the_answers()
    {
        await using var app = await StartAsync();

        var descriptions = app.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(group => group.Items).ToList();

        var rename = descriptions.Single(description => description is { HttpMethod: "PUT", RelativePath: "items/{id}/title" });
        rename.ParameterDescriptions.Should().HaveCount(2);
        rename.ParameterDescriptions.Should().ContainSingle(parameter => parameter.Name == "id" && parameter.Source == BindingSource.Path && parameter.Type == typeof(Guid));
        rename.ParameterDescriptions.Should().ContainSingle(parameter => parameter.Source == BindingSource.Body && parameter.Type == typeof(RenameItem.Command));
        rename.SupportedResponseTypes.Select(response => response.StatusCode).Should().BeEquivalentTo([200, 400, 404, 409]);
        rename.SupportedResponseTypes.Single(response => response.StatusCode is 200).Type.Should().Be<RenameItem.Command>();

        var own = descriptions.Single(description => description is { HttpMethod: "GET", RelativePath: "owners/{owner}/item" });
        own.SupportedResponseTypes.Select(response => response.StatusCode).Should().BeEquivalentTo([200, 400, 401, 403, 404]);

        var move = descriptions.Single(description => description is { HttpMethod: "POST" } && description.RelativePath!.StartsWith("shelves", StringComparison.Ordinal));
        move.ParameterDescriptions.Should().HaveCount(3).And.OnlyContain(parameter => parameter.Source == BindingSource.Path);
        move.SupportedResponseTypes.Select(response => response.StatusCode).Should().BeEquivalentTo([204, 400, 404, 409]);
    }

    [Fact]
    public async Task A_request_is_mapped_to_a_method_that_fits_it()
    {
        await using var app = WebApp.Build(typeof(EndpointTestFeatures), Choose);

        var getCommand = () => app.MapGet<AddItem.Command>("/items");
        var putRead = () => app.MapPut<GetItem.Request>("/items/{id}");
        var noRequest = () => app.MapPost<string>("/items");

        getCommand.Should().Throw<InvalidOperationException>().WithMessage("AddItem.Command is a Command, and a GET must not change anything*");
        putRead.Should().Throw<InvalidOperationException>().WithMessage("GetItem.Request only reads*");
        noRequest.Should().Throw<InvalidOperationException>().WithMessage("String is not a Request*");
    }

    [Fact]
    public async Task An_endpoint_needs_the_scope_of_its_http_request()
    {
        await using var app = WebApp.Build(typeof(EndpointTestFeatures), Choose, _ => { });

        var map = () => app.MapPost<AddItem.Command>("/items");

        map.Should().Throw<InvalidOperationException>().WithMessage("*call options.UseRequestScope() in AddDispatcher.");
    }

    private static Task<WebApp> StartAsync() => WebApp.StartAsync(typeof(EndpointTestFeatures), Choose, app =>
    {
        app.MapPost<AddItem.Command>("/items");
        app.MapPost<AddItem.Command>("/small-items").WithMetadata(new RequestSizeLimitAttribute(20));
        app.MapPost<MoveItem.Command>("/shelves/{color}/{position}/{at}");
        app.MapGet<GetOwnItem.Request>("/owners/{owner}/item");

        // The parameter of the group counts too.
        var item = app.MapGroup("/items/{id}");
        item.MapGet<GetItem.Request>("");
        item.MapPut<RenameItem.Command>("/title");
        item.MapDelete<RemoveItem.Command>("");
    });

    private static void Choose(DispatcherBuilder dispatcher)
    {
        dispatcher.WithIdempotency().WithIdempotencyStore<MemoryIdempotencyStore>();
        dispatcher.Services.AddSingleton<HandledCommands>();
        dispatcher.Services.AddSingleton<Counter>();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage> GetAsAsync(WebApp app, string user, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(HeaderAuthentication.Header, user);
        return await app.Client.SendAsync(request, CancellationToken);
    }

    private static async Task<HttpResponseMessage> PostWithKeyAsync(WebApp app, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/items") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", "key-1");
        return await app.Client.SendAsync(request, CancellationToken);
    }
}
