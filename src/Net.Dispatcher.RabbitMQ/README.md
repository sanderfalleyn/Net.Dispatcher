# Net.Dispatcher.RabbitMQ

Sends the events of [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher) through RabbitMQ, so other apps get them too. The Dispatcher publishes every event from its outbox to a durable topic exchange, and removes it from the outbox once RabbitMQ confirms it. Each event handler of the app gets a durable queue of its own, bound to the events it handles: what arrives there goes into the outbox, and from there to the handler, in a transaction of its own.

```shell
dotnet add package Net.Dispatcher.RabbitMQ
```

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>()
    .WithEvents()
    .WithRabbitMq(options =>
    {
        options.Uri = new Uri(builder.Configuration.GetConnectionString("RabbitMq")!);
        options.QueuePrefix = "todos.";
    });
```

| Option | Default | |
|---|---|---|
| `Uri` | Required | Such as `amqp://user:password@host:5672/`; `amqps` for TLS |
| `Exchange` | `net.dispatcher.events` | The topic exchange; the routing key is the name of the event: its `[EventName]`, or the full name of its type |
| `QueuePrefix` | None | Goes before the name of each handler, to name its queue. Give every app its own |
| `PrefetchCount` | 10 | How many events a queue hands out before they are acknowledged |
| `RedeliveryDelay` | 5 seconds | How long an event that could not be stored waits before it goes back to its queue |
| `QueueArguments` | None | The arguments of new queues, such as `x-dead-letter-exchange`; a queue that exists is used as it is |
| `ConfigureConnection` | None | Changes the `ConnectionFactory`, such as for a client certificate |

The instances of one app share its queues, so one of them handles each event; another app, with its own `QueuePrefix`, gets every event too. An app publishes its first event only once its own queues exist; those of another app exist once that one has started for the first time. An event may arrive twice: add [the inbox table](https://github.com/sanderfalleyn/Net.Dispatcher#the-inbox-table) to your database, and the second one is skipped.

The trace of a Command travels in the header `traceparent`, so the handlers in another app join it. Give an event that other apps receive an `[EventName]`, and change it with an alias: see [Names](https://github.com/sanderfalleyn/Net.Dispatcher#names). The queue of an old name of a handler is unbound, and what is left in it is still delivered.

After a lost connection, or when someone deletes a queue, the app sets up its queues and consumers again by itself.

`builder.Services.AddHealthChecks().AddDispatcherRabbitMq()` adds a health check that fails when RabbitMQ does not answer.

It depends on Net.Dispatcher and RabbitMQ.Client 7 or later. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#rabbitmq).
