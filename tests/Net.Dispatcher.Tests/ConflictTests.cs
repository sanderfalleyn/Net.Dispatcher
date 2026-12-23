using Microsoft.EntityFrameworkCore;
using Net.Dispatcher.Tests.TestInfrastructure;
using NHibernate;

namespace Net.Dispatcher.Tests;

public sealed class ConflictTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_row_that_changed_in_the_meantime_is_a_conflict_with_EF_Core()
    {
        await using var app = await CreateAppAsync("EntityFrameworkCore", typeof(ConflictTestFeatures.OnEntityFrameworkCore));

        var send = () => app.Dispatcher.SendAsync(new ConflictTestFeatures.OnEntityFrameworkCore.Command(), CancellationToken);

        (await send.Should().ThrowAsync<ConflictException>().WithMessage("The data was changed in the meantime.")).WithInnerException<DbUpdateConcurrencyException>();
        (await NameAsync(app)).Should().Be("original");
    }

    [Fact]
    public async Task A_row_that_changed_in_the_meantime_is_a_conflict_with_NHibernate()
    {
        await using var app = await CreateAppAsync("NHibernate", typeof(ConflictTestFeatures.OnNHibernate));

        var send = () => app.Dispatcher.SendAsync(new ConflictTestFeatures.OnNHibernate.Command(), CancellationToken);

        (await send.Should().ThrowAsync<ConflictException>()).WithInnerException<StaleStateException>();
        (await NameAsync(app)).Should().Be("original");
    }

    private static async Task<TestApp> CreateAppAsync(string provider, Type features)
    {
        var app = TestApp.Create(FeatureTypes.NestedIn(features), (dispatcher, connectionString) => Providers.Choose(dispatcher, provider, connectionString));
        await app.QueryAsync(db =>
        {
            db.Versioned.Add(new VersionedRow { Id = "a", Version = 1, Name = "original" });
            return db.SaveChangesAsync(CancellationToken);
        });
        return app;
    }

    private static Task<string> NameAsync(TestApp app) => app.QueryAsync(db => db.Versioned.Select(row => row.Name).SingleAsync(CancellationToken));
}
