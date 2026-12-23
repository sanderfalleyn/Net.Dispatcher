using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Net.Dispatcher.Events;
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

    private readonly List<IHostedService> started = [];

    public IDispatcher Dispatcher => outerScope.ServiceProvider.GetRequiredService<IDispatcher>();

    /// <summary>The app's services.</summary>
    public IServiceProvider Services => provider;

    /// <summary>The pipeline test Features, with EF Core transactions and FluentValidation.</summary>
    public static TestApp Create(ClaimsPrincipal? user = null, Action<DispatcherOptions>? configure = null) =>
        Create(PipelineTestFeatures.Types, (dispatcher, _) => dispatcher.WithEntityFrameworkCore<TestDbContext>().WithFluentValidation(), user, configure);

    /// <summary>
    /// <paramref name="features"/>, with the transaction provider and validators that <paramref name="choose"/> picks.
    /// It gets the connection string of the test's database.
    /// </summary>
    public static TestApp Create(IEnumerable<Type> features, Action<DispatcherBuilder, string> choose, ClaimsPrincipal? user = null, Action<DispatcherOptions>? configure = null)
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
        choose(services.AddDispatcher(features, configure), connectionString);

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

    /// <summary>Delivers the events that are due, and the events that their handlers raise, as the background service would.</summary>
    public async Task DeliverEventsAsync()
    {
        var delivery = provider.GetRequiredService<OutboxDelivery>();
        while (await delivery.DeliverDueAsync(TestContext.Current.CancellationToken) > 0)
        {
            // A handler may have raised more events.
        }
    }

    /// <summary>Starts the background services, as the host of a real app does; disposing the app stops them.</summary>
    public async Task StartHostedServicesAsync()
    {
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(TestContext.Current.CancellationToken);
            started.Add(service);
        }
    }

    /// <summary>The rows of the outbox, oldest first.</summary>
    public Task<List<OutboxMessage>> OutboxAsync() =>
        QueryAsync(db => db.Outbox.OrderBy(message => message.CreatedAt).ThenBy(message => message.Id).ToListAsync(TestContext.Current.CancellationToken));

    public async ValueTask DisposeAsync()
    {
        foreach (var service in started)
        {
            await service.StopAsync(CancellationToken.None);
        }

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
