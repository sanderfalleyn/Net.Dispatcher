using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>A test app with the event Features on EF Core and WithEvents, whose clock stands still until a test moves it.</summary>
public sealed class EventApp(TestApp app, TestClock clock, Deliveries deliveries, FailurePlan failures, Attempts attempts) : IAsyncDisposable
{
    public TestApp App { get; } = app;

    public TestClock Clock { get; } = clock;

    public Deliveries Deliveries { get; } = deliveries;

    public FailurePlan Failures { get; } = failures;

    public Attempts Attempts { get; } = attempts;

    /// <summary>The app; <paramref name="more"/> runs after WithEvents, to add a publisher or another strategy.</summary>
    public static EventApp Create(Action<EventOptions>? configure = null, ClaimsPrincipal? user = null, Action<DispatcherBuilder, string>? more = null)
    {
        var clock = new TestClock();
        var deliveries = new Deliveries();
        var failures = new FailurePlan();
        var attempts = new Attempts();
        var app = TestApp.Create(EventTestFeatures.Types, (dispatcher, connectionString) =>
        {
            dispatcher.WithEntityFrameworkCore<TestDbContext>().WithEvents(configure);
            AddEventServices(dispatcher.Services, clock, deliveries, failures, attempts);
            more?.Invoke(dispatcher, connectionString);
        }, user);
        return new EventApp(app, clock, deliveries, failures, attempts);
    }

    /// <summary>What the event handlers of <see cref="EventTestFeatures"/> need.</summary>
    public static void AddEventServices(IServiceCollection services, TestClock clock, Deliveries deliveries, FailurePlan failures, Attempts attempts)
    {
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        services.AddSingleton(deliveries);
        services.AddSingleton(failures);
        services.AddSingleton(attempts);
    }

    /// <summary>The ids of the Notes in the database, in order.</summary>
    public Task<List<string>> NotesAsync() =>
        App.QueryAsync(db => db.Notes.Select(note => note.Id).OrderBy(id => id).ToListAsync(TestContext.Current.CancellationToken));

    public ValueTask DisposeAsync() => App.DisposeAsync();
}
