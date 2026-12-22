using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.DapperTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>WithDapper: Net.Dispatcher.Dapper.</summary>
public sealed class DapperTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_command_is_committed()
    {
        await using var app = CreateApp();

        await app.Dispatcher.SendAsync(new InsertNote.Command("a"), CancellationToken);

        (await CountNotesAsync(app, "a")).Should().Be(1);
    }

    [Fact]
    public async Task A_failed_command_is_rolled_back()
    {
        await using var app = CreateApp();

        var send = () => app.Dispatcher.SendAsync(new InsertNote.Command("a", FailAfterInsert: true), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>();
        (await CountNotesAsync(app, "a")).Should().Be(0);
    }

    [Fact]
    public async Task A_command_runs_in_a_transaction_on_an_open_connection()
    {
        await using var app = CreateApp();

        var response = await app.Dispatcher.SendAsync(new Connection.Command(), CancellationToken);

        response.Should().Be(new Connection.Response(IsOpen: true, InTransaction: true));
    }

    [Fact]
    public async Task A_reading_request_gets_an_open_connection_without_a_transaction()
    {
        await using var app = CreateApp();

        var response = await app.Dispatcher.SendAsync(new Connection.Request(), CancellationToken);

        response.Should().Be(new Connection.Response(IsOpen: true, InTransaction: false));
    }

    [Fact]
    public async Task In_a_web_api_a_reading_request_after_a_command_has_no_transaction()
    {
        await using var app = CreateApp(options => options.UseRequestScope());

        await app.Dispatcher.SendAsync(new Connection.Command(), CancellationToken);
        var response = await app.Dispatcher.SendAsync(new Connection.Request(), CancellationToken);

        response.Should().Be(new Connection.Response(IsOpen: true, InTransaction: false));
    }

    private static TestApp CreateApp(Action<DispatcherOptions>? configure = null) =>
        TestApp.Create(Types, (dispatcher, connectionString) => dispatcher.WithDapper(_ => new SqliteConnection(connectionString)), configure: configure);

    private static Task<int> CountNotesAsync(TestApp app, string id) =>
        app.QueryAsync(db => db.Notes.CountAsync(note => note.Id == id, CancellationToken));
}
