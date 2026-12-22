using NHibernate;
using NHibernate.Cfg;
using NHibernate.Dialect;
using NHibernate.Driver;
using NHibernate.Mapping.ByCode;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>The Notes table of the test database, as NHibernate sees it.</summary>
public sealed class NoteRow
{
    public string Id { get; set; } = "";
}

public static class NHibernateSetup
{
    public static ISessionFactory CreateSessionFactory(string connectionString)
    {
        var mapper = new ModelMapper();
        mapper.Class<NoteRow>(map =>
        {
            map.Table("Notes");
            map.Lazy(false);
            map.Id(note => note.Id, id => id.Generator(Generators.Assigned));
        });

        var configuration = new Configuration();
        configuration.DataBaseIntegration(database =>
        {
            database.Dialect<SQLiteDialect>();
            database.Driver<MicrosoftDataSqliteDriver>();
            database.ConnectionString = connectionString;
        });
        configuration.AddMapping(mapper.CompileMappingForAllExplicitlyAddedEntities());
        return configuration.BuildSessionFactory();
    }
}

/// <summary>NHibernate has no driver for Microsoft.Data.Sqlite, the SQLite library of the tests.</summary>
public sealed class MicrosoftDataSqliteDriver()
    : ReflectionBasedDriver("Microsoft.Data.Sqlite", "Microsoft.Data.Sqlite.SqliteConnection", "Microsoft.Data.Sqlite.SqliteCommand")
{
    public override bool UseNamedPrefixInSql => true;

    public override bool UseNamedPrefixInParameter => true;

    public override string NamedPrefix => "@";

    public override bool SupportsMultipleOpenReaders => false;
}
