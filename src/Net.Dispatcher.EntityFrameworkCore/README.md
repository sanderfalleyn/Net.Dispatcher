# Net.Dispatcher.EntityFrameworkCore

Runs every Command of [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher) in an EF Core transaction: the Dispatcher begins it, calls `SaveChangesAsync` after the Handler and commits. An exception rolls it back. A Request that only reads gets a DbContext that does not track changes.

```shell
dotnet add package Net.Dispatcher.EntityFrameworkCore
```

```csharp
builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>();
```

A Handler injects `AppDbContext`. It may call `SaveChangesAsync` itself when it needs a generated id; that stays inside the transaction. When a Command fails, the DbContext forgets its changes, so in a Web API a later Command on the same DbContext cannot save them.

With a retrying execution strategy, such as `EnableRetryOnFailure()`, a transient failure rolls the Command back and runs it again in a new transaction, Handler included: keep work outside the database out of a Handler, or make it safe to repeat.

For the events of `WithEvents`, map the outbox in your DbContext and add a migration; the events of a Command are saved in its transaction:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddDispatcherOutbox();
```

With a message broker, such as RabbitMQ, add `.AddDispatcherInbox()` too: an event that the broker brings twice is then handled once. For the Commands of `WithIdempotency`, add `.AddDispatcherIdempotency()`.

A row whose concurrency token changed in the meantime becomes a `ConflictException`.

It depends on Net.Dispatcher and EF Core 10 or later. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#readme).
