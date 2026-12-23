using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NHibernate;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>The transaction providers, for the tests of what they must all do the same.</summary>
public static class Providers
{
    public static TheoryData<string> All => new() { "EntityFrameworkCore", "Dapper", "NHibernate" };

    public static void Choose(DispatcherBuilder dispatcher, string provider, string connectionString)
    {
        switch (provider)
        {
            case "EntityFrameworkCore":
                dispatcher.WithEntityFrameworkCore<TestDbContext>();
                dispatcher.Services.AddScoped<INoteWriter, EntityFrameworkCoreNoteWriter>();
                break;
            case "Dapper":
                dispatcher.WithDapper(_ => new SqliteConnection(connectionString)).WithDapperInboxTable();
                dispatcher.Services.AddScoped<INoteWriter, DapperNoteWriter>();
                break;
            case "NHibernate":
                dispatcher.Services.AddSingleton(NHibernateSetup.CreateSessionFactory(connectionString));
                dispatcher.Services.AddScoped(services => services.GetRequiredService<ISessionFactory>().OpenSession());
                dispatcher.WithNHibernate();
                dispatcher.Services.AddScoped<INoteWriter, NHibernateNoteWriter>();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(provider), provider, "No such provider.");
        }
    }
}

/// <summary>Adds a Note through the chosen provider, so one Feature can test all of them.</summary>
public interface INoteWriter
{
    Task AddAsync(string id, CancellationToken cancellationToken);
}

internal sealed class EntityFrameworkCoreNoteWriter(TestDbContext db) : INoteWriter
{
    public Task AddAsync(string id, CancellationToken cancellationToken)
    {
        db.Notes.Add(new Note(id));
        return Task.CompletedTask;
    }
}

internal sealed class DapperNoteWriter(DbSession session) : INoteWriter
{
    public async Task AddAsync(string id, CancellationToken cancellationToken)
    {
        await using var command = session.Connection.CreateCommand();
        command.CommandText = "INSERT INTO Notes (Id) VALUES (@Id)";
        command.Transaction = session.Transaction;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@Id";
        parameter.Value = id;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

internal sealed class NHibernateNoteWriter(ISession session) : INoteWriter
{
    public Task AddAsync(string id, CancellationToken cancellationToken) => session.SaveAsync(new NoteRow { Id = id }, cancellationToken);
}
