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
        mapper.Class<VersionedRow>(map =>
        {
            map.Table("Versioned");
            map.Lazy(false);
            map.Id(row => row.Id, id => id.Generator(Generators.Assigned));
            map.Version(row => row.Version, _ => { });
            map.Property(row => row.Name);
        });

        var configuration = new Configuration();
        configuration.DataBaseIntegration(database =>
        {
            database.Dialect<SQLiteDialect>();
            database.Driver<MicrosoftDataSqliteDriver>();
            database.ConnectionString = connectionString;

            // By default NHibernate reads the reserved words from GetSchema("DataTypes"), which Microsoft.Data.Sqlite does not have.
            database.KeywordsAutoImport = Hbm2DDLKeyWords.None;
        });
        configuration.AddMapping(mapper.CompileMappingForAllExplicitlyAddedEntities());
        configuration.AddDispatcherOutbox().AddDispatcherInbox().AddDispatcherIdempotency();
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
