using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using NHibernate;
using static Net.Dispatcher.Tests.NHibernateTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>WithNHibernate: Net.Dispatcher.NHibernate.</summary>
public sealed class NHibernateTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_command_is_flushed_and_committed()
    {
        await using var app = CreateApp();

        await app.Dispatcher.SendAsync(new AddNote.Command("a"), CancellationToken);

        (await CountNotesAsync(app, "a")).Should().Be(1);
    }

    [Fact]
    public async Task A_failed_command_is_rolled_back()
    {
        await using var app = CreateApp();

        var send = () => app.Dispatcher.SendAsync(new AddNote.Command("a", AddNote.Failure.AfterFlush), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>();
        (await CountNotesAsync(app, "a")).Should().Be(0);
    }

    [Fact]
    public async Task In_a_web_api_the_changes_of_a_failed_command_are_not_saved_by_the_next_one()
    {
        await using var app = CreateApp(options => options.UseRequestScope());

        var fail = () => app.Dispatcher.SendAsync(new AddNote.Command("failed", AddNote.Failure.BeforeFlush), CancellationToken);
        await fail.Should().ThrowAsync<InvalidOperationException>();
        await app.Dispatcher.SendAsync(new AddNote.Command("saved"), CancellationToken);

        (await CountNotesAsync(app, "failed")).Should().Be(0);
        (await CountNotesAsync(app, "saved")).Should().Be(1);
    }

    [Fact]
    public async Task A_reading_request_never_flushes_and_a_command_after_it_does()
    {
        await using var app = CreateApp(options => options.UseRequestScope());

        var read = await app.Dispatcher.SendAsync(new FlushModeOf.Request(), CancellationToken);
        var command = await app.Dispatcher.SendAsync(new FlushModeOf.Command(), CancellationToken);

        read.Mode.Should().Be(FlushMode.Manual);
        command.Mode.Should().Be(FlushMode.Auto);
    }

    private static TestApp CreateApp(Action<DispatcherOptions>? configure = null) =>
        TestApp.Create(Types, (dispatcher, connectionString) =>
        {
            dispatcher.Services.AddSingleton(NHibernateSetup.CreateSessionFactory(connectionString));
            dispatcher.Services.AddScoped(provider => provider.GetRequiredService<ISessionFactory>().OpenSession());
            dispatcher.WithNHibernate();
        }, configure: configure);

    private static Task<int> CountNotesAsync(TestApp app, string id) =>
        app.QueryAsync(db => db.Notes.CountAsync(note => note.Id == id, CancellationToken));
}
