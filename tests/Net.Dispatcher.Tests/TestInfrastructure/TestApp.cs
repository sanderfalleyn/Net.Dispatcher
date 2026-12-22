using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>
/// An app with the pipeline test Features and its own in-memory SQLite database. The outer scope plays the part
/// of a Blazor circuit, or of the HTTP request with <see cref="DispatcherOptions.UseRequestScope"/>, so every
/// Request goes through the Dispatcher exactly as it does from a page or an endpoint.
/// </summary>
public sealed class TestApp(ServiceProvider provider, SqliteConnection keepAlive) : IAsyncDisposable
{
    private readonly AsyncServiceScope outerScope = provider.CreateAsyncScope();

    public IDispatcher Dispatcher => outerScope.ServiceProvider.GetRequiredService<IDispatcher>();

    public static TestApp Create(ClaimsPrincipal? user = null, Action<DispatcherOptions>? configure = null)
    {
        // Every DbContext opens its own connection, as with a real database. The database lives as long as one stays open.
        var connectionString = $"Data Source=Tests{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var keepAlive = new SqliteConnection(connectionString);
        keepAlive.Open();

        var authenticationStateProvider = Substitute.For<AuthenticationStateProvider>();
        authenticationStateProvider.GetAuthenticationStateAsync()
            .Returns(new AuthenticationState(user ?? Users.Anonymous));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(options => options.AddPolicy(Users.AdminPolicy, policy => policy.RequireRole(Users.AdminRole)));
        services.AddScoped(_ => authenticationStateProvider);
        services.AddDbContext<TestDbContext>(options => options.UseSqlite(connectionString));
        services.AddScoped<ScopeMarker>();
        services.AddDispatcher<TestDbContext>(PipelineTestFeatures.Types, configure);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        CreateDatabase(provider);

        // With UseRequestScope the Dispatcher takes the user from the HTTP request; this one flows into the test's awaits.
        if (provider.GetService<IHttpContextAccessor>() is { } httpContextAccessor)
        {
            httpContextAccessor.HttpContext = new DefaultHttpContext { User = user ?? Users.Anonymous };
        }

        return new TestApp(provider, keepAlive);
    }

    /// <summary>Looks at the database directly, outside the Dispatcher.</summary>
    public async Task<T> QueryAsync<T>(Func<TestDbContext, Task<T>> query)
    {
        await using var scope = provider.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<TestDbContext>());
    }

    public async ValueTask DisposeAsync()
    {
        await outerScope.DisposeAsync();
        await provider.DisposeAsync();
        await keepAlive.DisposeAsync();
    }

    private static void CreateDatabase(ServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreated();
    }
}

public static class Users
{
    public const string AdminPolicy = "Admin";
    public const string AdminRole = "Admin";

    public static ClaimsPrincipal Anonymous { get; } = new(new ClaimsIdentity());

    public static ClaimsPrincipal Admin { get; } = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "admin-1"), new Claim(ClaimTypes.Role, AdminRole)],
        authenticationType: "Test"));
}
