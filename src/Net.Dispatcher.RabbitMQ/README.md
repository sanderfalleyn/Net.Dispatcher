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
| `Exchange` | `net.dispatcher.events` | The topic exchange; the routing key is the full name of the event's type |
| `QueuePrefix` | None | Goes before the full name of each handler's type, to name its queue. Give every app its own |
| `PrefetchCount` | 10 | How many events a queue hands out before they are acknowledged |
| `RedeliveryDelay` | 5 seconds | How long an event that could not be stored waits before it goes back to its queue |

The instances of one app share its queues, so one of them handles each event; another app, with its own `QueuePrefix`, gets every event too. The queues exist once the app has started for the first time. An event may arrive twice: make a handler safe to repeat.

It depends on Net.Dispatcher and RabbitMQ.Client 7 or later. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#rabbitmq).
