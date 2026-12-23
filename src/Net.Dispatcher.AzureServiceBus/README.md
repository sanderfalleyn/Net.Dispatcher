# Net.Dispatcher.AzureServiceBus

Sends the events of [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher) through Azure Service Bus, so other apps get them too. The Dispatcher publishes every event from its outbox to a topic, and removes it from the outbox once Azure Service Bus has it. Each event handler of the app gets a subscription of its own, with a rule for the events it handles: what arrives there goes into the outbox, and from there to the handler, in a transaction of its own.

```shell
dotnet add package Net.Dispatcher.AzureServiceBus
```

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>()
    .WithEvents()
    .WithAzureServiceBus(options =>
    {
        options.FullyQualifiedNamespace = "myapp.servicebus.windows.net";
        options.Credential = new DefaultAzureCredential(); // from the package Azure.Identity
        options.SubscriptionPrefix = "todos.";
    });
```

| Option | Default | |
|---|---|---|
| `FullyQualifiedNamespace`, `Credential` | None | The namespace, and how the app signs in to it |
| `ConnectionString` | None | Instead of those two |
| `Topic` | `net.dispatcher.events` | The topic; the subject of a message is the name of the event: its `[EventName]`, or the full name of its type |
| `SubscriptionPrefix` | None | Goes before the name of each handler, to name its subscription. Give every app its own |
| `CreateEntities` | `true` | Whether the app creates the topic, the subscriptions and the rules that do not exist |
| `MaxConcurrentCalls` | 1 | How many events of one subscription the app stores at the same time |
| `RedeliveryDelay` | 30 seconds | How long an event that could not be stored waits before it goes back to its subscription |
| `MaxDeliveryCount` | 1000 | How often a subscription that the app creates brings such an event, before it goes to the dead-letter queue. The emulator allows at most 10 |
| `ConfigureClient` | None | Changes the `ServiceBusClientOptions`, such as the transport |
| `AdministrationConnectionString` | None | For the emulator, which creates topics and subscriptions on another port |

- **Topics need the Standard or Premium tier.**
- **Creating the topic and the subscriptions needs the role Azure Service Bus Data Owner**, or a connection string with the Manage right. With `CreateEntities = false`, the roles Data Sender and Data Receiver are enough. You then create a subscription per handler, with the name that `options.SubscriptionOf(EventNames.Of(typeof(SendInvoice)))` returns, and a correlation rule on the subject for each event it handles, instead of the `$Default` rule. After you rename a handler, remove the rules of its old subscription; what is left in it is still delivered.
- **The name of a subscription has at most 50 characters.** Of a longer name the end is kept, with a hash behind it. An `[EventHandlerName]` keeps it short and readable.
- **The instances of one app share its subscriptions**, so one of them handles each event; another app, with its own `SubscriptionPrefix`, gets every event too. An app publishes its first event only once its own subscriptions exist; those of another app exist once that one has started for the first time.
- **An event may arrive twice**: add [the inbox table](https://github.com/sanderfalleyn/Net.Dispatcher#the-inbox-table) to your database, and the second one is skipped.
- **An event is as large as its tier allows**: 256 KB in Standard. A larger one stays in the outbox until the Dispatcher gives it up.

With the [emulator](https://learn.microsoft.com/azure/service-bus-messaging/overview-emulator) on your own machine:

```csharp
.WithAzureServiceBus(options =>
{
    options.ConnectionString = "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    options.AdministrationConnectionString = "Endpoint=sb://localhost:5300;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    options.MaxDeliveryCount = 10;
});
```

The trace of a Command travels in the property `traceparent`, so the handlers in another app join it. Give an event that other apps receive an `[EventName]`, and change it with an alias: see [Names](https://github.com/sanderfalleyn/Net.Dispatcher#names). The subscription of an old name of a handler gets no new events, and what is left in it is still delivered.

`builder.Services.AddHealthChecks().AddDispatcherAzureServiceBus()` adds a health check that fails when Azure Service Bus does not answer.

It depends on Net.Dispatcher and Azure.Messaging.ServiceBus 7.20.1 or later. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#azure-service-bus).
