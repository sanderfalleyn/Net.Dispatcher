# Net.Dispatcher.NHibernate

Runs every Command of [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher) in a transaction of the NHibernate session of its scope: the Dispatcher begins it, flushes the session after the Handler and commits. An exception rolls it back and clears the session. A Request that only reads runs with `FlushMode.Manual`, so it never flushes.

```shell
dotnet add package Net.Dispatcher.NHibernate
```

Register the `ISession` as a scoped service yourself, then choose the provider:

```csharp
builder.Services.AddSingleton(sessionFactory);
builder.Services.AddScoped(provider => provider.GetRequiredService<ISessionFactory>().OpenSession());
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithNHibernate();
```

For the events of `WithEvents`, map the outbox before you build the session factory, and create its table with the script in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#the-outbox-table), or in SQL Server and SQLite with `SchemaUpdate`; the events of a Command are saved in its transaction:

```csharp
configuration.AddDispatcherOutbox(); // and .AddDispatcherInbox() with a message broker, .AddDispatcherIdempotency() for WithIdempotency
var sessionFactory = configuration.BuildSessionFactory();
```

A row whose version changed in the meantime becomes a `ConflictException`.

A Handler injects `ISession`. It depends on Net.Dispatcher and NHibernate 5.5.2 or later. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#readme).
