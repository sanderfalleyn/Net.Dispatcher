# Net.Dispatcher.Dapper

Runs every Command of [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher) in an ADO.NET transaction, for Dapper or plain ADO.NET. Every scope gets a `DbSession` with a connection of its own: the Dispatcher opens it, begins a transaction for a Command and commits it after the Handler. An exception rolls it back. A Request that only reads gets the open connection without a transaction.

```shell
dotnet add package Net.Dispatcher.Dapper
```

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithDapper(_ => new SqlConnection(connectionString));
```

A Handler injects the `DbSession` and passes its `Transaction` to every call:

```csharp
public sealed class Handler(DbSession session) : ICommandHandler<Command>
{
    public async Task HandleAsync(Command command, CancellationToken cancellationToken) =>
        await session.Connection.ExecuteAsync(
            new CommandDefinition("INSERT INTO Todos (Title) VALUES (@Title)", new { command.Title }, session.Transaction, cancellationToken: cancellationToken));
}
```

For the events of `WithEvents`, create the table `DispatcherOutbox` with the script in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#the-outbox-table); the events of a Command are inserted in its transaction. A table of 0.5 needs the column `TraceParent`: see [Upgrading from 0.5](https://github.com/sanderfalleyn/Net.Dispatcher#upgrading-from-05). `WithDapperOutboxTable("dispatcher.Outbox")` chooses another table. The SQL works in SQL Server, PostgreSQL, MySQL and SQLite. With a message broker, such as RabbitMQ, create the [inbox table](https://github.com/sanderfalleyn/Net.Dispatcher#the-inbox-table) too and call `WithDapperInboxTable()`: an event that the broker brings twice is then handled once. For the Commands of `WithIdempotency`, create the table in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#a-command-that-arrives-twice).

It works with any ADO.NET `DbConnection` and depends on nothing but Net.Dispatcher: add Dapper to your app yourself. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#readme).
