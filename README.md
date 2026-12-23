# Net.Dispatcher

A dispatcher for Blazor Server apps and Web APIs that put every use case in a Feature: a Request, its Handler and, optionally, its Validator. A component or an endpoint sends the Request through `IDispatcher`, and the Dispatcher:

- runs every Request in the right DI scope: in Blazor Server a scope of its own, in a Web API the scope of the HTTP request;
- checks who may send the Request: its `[Authorize]` or `[AllowAnonymous]`, or a provider of your own, and authorizers that look at its data;
- runs its validators, such as FluentValidation Validators, and validation providers of your own;
- runs a Command in a transaction of the database library you choose, saves and commits it: EF Core, Dapper or NHibernate;
- stores the events a Command raises in an outbox, in its transaction, and delivers them to their handlers after the commit: in the app, or through RabbitMQ or Azure Service Bus;
- logs the name and duration of every Request, never its contents, and reports traces and metrics for OpenTelemetry, whose trace goes on in the handlers of its events.

The app refuses to start when a Request has no Handler, more than one, or no authorization attribute (unless a provider of your own authorizes instead).

## Packages

`Net.Dispatcher` itself has no package dependencies: not on FluentValidation, nor on any database library. The other packages are optional; add only those of the libraries you use:

| Package | Adds | Depends on |
|---|---|---|
| `Net.Dispatcher` | The Dispatcher, the pipeline, authorization, validation, events, Blazor forms, and endpoints with ProblemDetails for a Web API | No packages: only ASP.NET Core, which comes with .NET |
| `Net.Dispatcher.EntityFrameworkCore` | `WithEntityFrameworkCore<TDbContext>()`, and the tables for events and idempotency | EF Core 10 or later |
| `Net.Dispatcher.Dapper` | `WithDapper(...)` and `DbSession`, for Dapper or plain ADO.NET, and the tables for events and idempotency | Nothing: not even Dapper |
| `Net.Dispatcher.NHibernate` | `WithNHibernate()`, and the tables for events and idempotency | NHibernate 5.5.2 or later |
| `Net.Dispatcher.FluentValidation` | `WithFluentValidation()` | FluentValidation 12 or later |
| `Net.Dispatcher.RabbitMQ` | `WithRabbitMq(...)`: events through RabbitMQ, to this app and to others | RabbitMQ.Client 7 or later |
| `Net.Dispatcher.AzureServiceBus` | `WithAzureServiceBus(...)`: the same, through Azure Service Bus | Azure.Messaging.ServiceBus 7.20.1 or later |
| `Net.Dispatcher.Analyzers` | [Warnings in the editor](#in-the-editor) for what would keep the app from starting | Nothing, and nothing of it ends up in the app |
| `Net.Dispatcher.Testing` | [Fakes](#testing) of the dispatcher, the events and the user, for tests | Nothing |

Every package but `Net.Dispatcher.Analyzers` brings `Net.Dispatcher` with it. They all need .NET 10.

## Install

`Net.Dispatcher` on its own is enough to start:

```shell
dotnet add package Net.Dispatcher
```

```csharp
builder.Services.AddAuthorization();
builder.Services.AddDispatcher(typeof(Program).Assembly);
```

Every Request is then authorized, and checked by the [validators of your own](#validation), but no Command gets a transaction. For transactions, and for FluentValidation Validators, add the package of the library you use from the [table above](#packages), and call its method on the builder that `AddDispatcher` returns. An app with EF Core and FluentValidation, for example:

```shell
dotnet add package Net.Dispatcher.EntityFrameworkCore
dotnet add package Net.Dispatcher.FluentValidation
```

```csharp
builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddAuthorization();
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>()
    .WithFluentValidation();
```

An app without FluentValidation leaves out `Net.Dispatcher.FluentValidation` and `.WithFluentValidation()`, and then has no FluentValidation installed. The same goes for the database packages.

`AddDispatcher` registers every Handler, `IRequestValidator<TRequest>` and `IRequestAuthorizer<TRequest>` in the assembly, and every class whose name ends in `Query`. It returns a builder on which you choose the [transactions](#transactions) and the [validation](#validation). Call it once; when the Features are in several assemblies, add the others with `options.AddAssembly(assembly)`.

For a Web API, with the same packages:

```csharp
builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddAuthorization();
builder.Services.AddDispatcher(typeof(Program).Assembly, options => options.UseRequestScope())
    .WithEntityFrameworkCore<AppDbContext>()
    .WithFluentValidation();
builder.Services.AddDispatcherProblemDetails();

var app = builder.Build();
app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
```

`AddDispatcherProblemDetails` turns rejected Requests into ProblemDetails responses: see [Rejected Requests](#rejected-requests).

## Which DI scope

**Blazor Server**, the default. A component lives in the scope of its circuit, which lasts as long as the user's connection: often hours. A scoped DbContext or connection injected there is shared by every event handler on the page, is not thread-safe, and fills up with stale state. The Dispatcher creates a scope for every `SendAsync`, resolves the Handler, the validators and the database objects in it, and disposes it afterwards. It copies the user from the circuit's `AuthenticationStateProvider` into `ICurrentUser` in that scope.

**A Web API**, with `UseRequestScope()`. The scope of an HTTP request already ends with the request, so the Dispatcher creates none: every Request runs in the scope of the HTTP request, and the Requests of one HTTP request share its DbContext, connection or session. `ICurrentUser` is the user of `HttpContext.User`, or anonymous outside an HTTP request. Every transaction provider leaves the shared object as it found it after a Request. Send the Requests of one HTTP request one after another, not in parallel: none of these objects is thread-safe.

## Transactions

The Dispatcher runs a Command in a transaction: it begins one, runs the Handler, saves and commits. An exception rolls it back. A Request that only reads gets no transaction. Choose the library on the builder that `AddDispatcher` returns:

| Provider | A Command | A Request that only reads | A Handler injects |
|---|---|---|---|
| `WithEntityFrameworkCore<AppDbContext>()` | Begins a transaction, calls `SaveChangesAsync` after the Handler, commits | Its DbContext does not track changes | `AppDbContext` |
| `WithDapper(_ => new SqlConnection(connectionString))` | Opens the connection, begins a transaction, commits after the Handler | Gets the open connection, without a transaction | `DbSession` |
| `WithNHibernate()` | Begins a transaction of the session, flushes it after the Handler, commits | Never flushes | `ISession` |
| None | No transaction: what a Handler saves stays saved when it fails afterwards | Nothing changes | |

### EF Core

```shell
dotnet add package Net.Dispatcher.EntityFrameworkCore
```

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>();
```

Register the DbContext as a scoped service, as `AddDbContext` does. A Handler may call `SaveChangesAsync` itself when it needs a generated id; that stays inside the transaction. When a Command fails, the DbContext forgets its changes, so a later Command on the same DbContext cannot save them.

**Retrying transient failures.** With a retrying execution strategy, such as `EnableRetryOnFailure()` for SQL Server or Azure SQL, the Dispatcher runs every Command through that strategy, as EF Core requires for a transaction of your own:

```csharp
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString, sqlServer => sqlServer.EnableRetryOnFailure()));
```

On a transient failure, such as a dropped connection, the Command is rolled back, the DbContext forgets its changes, and the strategy runs the Command again in a new transaction: your own steps and the Handler included. So a Handler may run more than once. Keep work outside the database, such as sending a mail, out of it, or make that work safe to repeat. After the last retry the Request fails with EF Core's `RetryLimitExceededException`. A failure during the commit itself can mean that the commit did succeed: EF Core's documentation on connection resiliency describes how to check. Without a retrying strategy, a Command runs once.

### Dapper

```shell
dotnet add package Net.Dispatcher.Dapper
```

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithDapper(_ => new SqlConnection(connectionString));
```

Every scope gets a `DbSession` with a connection of its own; the Dispatcher opens it, and the scope disposes it. A Handler injects the `DbSession` and passes its `Transaction` to every call:

```csharp
public sealed class Handler(DbSession session) : ICommandHandler<Command>
{
    public async Task HandleAsync(Command command, CancellationToken cancellationToken) =>
        await session.Connection.ExecuteAsync(
            new CommandDefinition("INSERT INTO Todos (Title) VALUES (@Title)", new { command.Title }, session.Transaction, cancellationToken: cancellationToken));
}
```

`Transaction` is null in a Request that only reads. The package works with any ADO.NET `DbConnection`, with Dapper or without it, and does not depend on Dapper.

### NHibernate

```shell
dotnet add package Net.Dispatcher.NHibernate
```

```csharp
builder.Services.AddSingleton(sessionFactory);
builder.Services.AddScoped(provider => provider.GetRequiredService<ISessionFactory>().OpenSession());
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithNHibernate();
```

Register the `ISession` as a scoped service yourself, as above. A Handler injects it. A Request that only reads runs with `FlushMode.Manual`, and the session gets its flush mode back afterwards. When a Command fails, the Dispatcher clears the session, so a later Command on the same session cannot flush the changes that were rolled back.

### A provider of your own

Implement `ITransactionProvider` and choose it with `WithTransactions<TProvider>()`. The Dispatcher resolves it from the Request's scope:

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithTransactions<MyTransactions>();
```

One app chooses one provider; a second one stops the app at startup.

## Validation

**FluentValidation**, with `WithFluentValidation()` from `Net.Dispatcher.FluentValidation`. It registers every FluentValidation Validator in the assembly, such as the Validator nested in a Feature, and runs the Validators of a Request before its Handler. A `ValidationException` that a Handler throws, for instance from `ValidateAndThrowAsync`, is rejected the same way.

**A validator of your own** for one Request implements `IRequestValidator<TRequest>`. `AddDispatcher` registers it; it needs no other package:

```csharp
public sealed class Validator : IRequestValidator<Command>
{
    public Task<IReadOnlyList<ValidationError>> ValidateAsync(Command command, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ValidationError>>(
            command.Title is "" ? [new ValidationError(nameof(Command.Title), "Enter a title.")] : []);
}
```

**A validation provider of your own** checks every Request, for a rule that holds for many of them. It implements `IValidationProvider`, and you add it with `WithValidation<TProvider>()`, next to FluentValidation or without it. This one checks the DataAnnotations attributes, such as `[property: EmailAddress]` on a parameter of the Request:

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>()
    .WithFluentValidation()
    .WithValidation<DataAnnotationsValidation>();
```

```csharp
using System.ComponentModel.DataAnnotations;

public sealed class DataAnnotationsValidation : IValidationProvider
{
    public Task<IReadOnlyList<ValidationError>> ValidateAsync<TRequest>(TRequest request, CancellationToken cancellationToken)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request!, new ValidationContext(request!), results, validateAllProperties: true);

        return Task.FromResult<IReadOnlyList<ValidationError>>(results
            .SelectMany(result => result.MemberNames.DefaultIfEmpty("").Select(member => new ValidationError(member, result.ErrorMessage ?? "")))
            .ToList());
    }
}
```

The Dispatcher resolves it from the Request's scope, so it may inject what it needs. An app may add several providers; one added twice runs once.

Without any of these, no Request is validated. The Dispatcher runs every validator of a Request and every validation provider, and rejects the Request with an `InvalidRequestException` that holds the errors of all of them.

## Authorization

The Dispatcher does not sign users in: it takes the user the app signed in, from the Blazor circuit or from `HttpContext.User` (see [Which DI scope](#which-di-scope)), and gives it to every Handler, validator and authorizer as `ICurrentUser`. Before validation it asks two things, and rejects the Request with a `ForbiddenException` when either says no:

1. **The authorization provider**: may this user send this kind of Request? By default, the Request's `[Authorize]` or `[AllowAnonymous]`.
2. **Every authorizer of the Request**: may this user send it with this data?

### The attributes

`[Authorize]` takes the policies and roles of ASP.NET Core, which the Dispatcher checks through `IAuthorizationService`; register them with `AddAuthorization()`. An attribute of your own that brings its requirements, with `IAuthorizationRequirementData`, works too. The Dispatcher passes the Request as the resource, so a resource-based `AuthorizationHandler<TRequirement, TRequest>` of a policy can look at its data.

An authentication scheme, such as in `[Authorize(AuthenticationSchemes = "Partner")]`, says how a user signs in, and that happens before the Dispatcher: an endpoint of [`MapGet` and the like](#endpoints) uses the schemes of its Request. The Dispatcher cannot see afterwards which scheme signed the user in, so on an endpoint that you write yourself, repeat them with `RequireAuthorization`.

### An authorizer per Request

An authorizer implements `IRequestAuthorizer<TRequest>`, and nests in the Feature like its Validator. `AddDispatcher` registers it; it gets the Request and may inject what it needs:

```csharp
public static class CompleteTodo
{
    [Authorize]
    public sealed record Command(int TodoId) : ICommand;

    // Only the owner completes a Todo.
    public sealed class Authorizer(AppDbContext db, ICurrentUser user) : IRequestAuthorizer<Command>
    {
        public Task<bool> IsAllowedAsync(Command command, CancellationToken cancellationToken) =>
            db.Todos.AnyAsync(todo => todo.Id == command.TodoId && todo.OwnerId == user.Id, cancellationToken);
    }

    public sealed class Handler(AppDbContext db) : ICommandHandler<Command>
    {
        // ...
    }
}
```

A Request may have several; every one must allow it. They run only after the provider allowed the Request, so after `[Authorize]` the user is signed in.

One authorizer can check many Requests: write it for an interface, and it runs for every Request that has that interface. The same goes for a validator.

```csharp
public interface IProjectRequest
{
    int ProjectId { get; }
}

public sealed class ProjectAuthorizer(AppDbContext db, ICurrentUser user) : IRequestAuthorizer<IProjectRequest>
{
    public Task<bool> IsAllowedAsync(IProjectRequest request, CancellationToken cancellationToken) =>
        db.Members.AnyAsync(member => member.ProjectId == request.ProjectId && member.UserId == user.Id, cancellationToken);
}
```

### An authorization provider of your own

For authorization that is not in attributes, such as permissions kept in a database, implement `IAuthorizationProvider` and choose it with `AuthorizeWith<TProvider>()`. It decides for every Request instead of the attributes: a Request then needs neither `[Authorize]` nor `[AllowAnonymous]`, the startup check for them is off, and the Dispatcher no longer uses the ASP.NET Core policies. The authorizers of a Request still run after it.

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly, options => options.AuthorizeWith<PermissionAuthorization>())
    .WithEntityFrameworkCore<AppDbContext>();
```

```csharp
public sealed class PermissionAuthorization(IPermissions permissions, ICurrentUser user) : IAuthorizationProvider
{
    // Generic in the Request type: typeof(TRequest) names the kind of Request, request holds its data.
    public Task<bool> IsAllowedAsync<TRequest>(TRequest request, CancellationToken cancellationToken) =>
        permissions.MayAsync(user.Id, typeof(TRequest), cancellationToken);
}
```

The Dispatcher resolves it from the Request's scope. One app chooses one provider; a second one stops the app at startup. Deny what the provider does not know: a Request that it lets through by accident is not protected.

### Before validation

The provider and the authorizers run before validation, so a user who may not send a Request never learns which of its fields are wrong. They also get invalid Requests, such as an empty id: deny those, or let the validators reject them by allowing them. They run before the transaction too, so read with `AnyAsync` or `AsNoTracking`, and do not change data. `IDispatcher.ValidateAsync` runs them as well, so a form with `DispatcherValidation` runs them every time a field changes: keep them quick.

## Events

A Handler can tell the rest of the app what happened, such as "this todo is completed", without knowing who reacts to it. It raises an event, and every event handler of that event runs after the Command committed, each in a transaction of its own:

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>()
    .WithEvents();
```

```csharp
public sealed record TodoCompleted(int TodoId) : IEvent;

public sealed class Handler(AppDbContext db, IEvents events) : ICommandHandler<Command>
{
    public async Task HandleAsync(Command command, CancellationToken cancellationToken)
    {
        var todo = await db.Todos.SingleAsync(todo => todo.Id == command.Id, cancellationToken);
        todo.Complete();
        events.Raise(new TodoCompleted(todo.Id));
    }
}

public sealed class AwardPoints(AppDbContext db, ICurrentUser user) : IEventHandler<TodoCompleted>
{
    public async Task HandleAsync(TodoCompleted @event, CancellationToken cancellationToken)
    {
        var player = await db.Players.SingleAsync(player => player.UserId == user.Id, cancellationToken);
        player.Award(10);
    }
}
```

`WithEvents` registers every `IEventHandler<TEvent>` of the assembly. A handler gets events of exactly the type it names, not those that derive from it, and the app refuses to start with a handler of an interface or an abstract class. How the events travel:

- **The outbox.** `Raise` stores nothing yet. The Dispatcher adds the events to the outbox, a table in the app's own database, in the transaction of the Command: they are stored if and only if the Command commits. A failed Command stores none, nor does a failed attempt of a retrying EF Core strategy.
- **The delivery.** A background service delivers them: right after the commit, and every `PollingInterval` for the events of other instances and for retries. Each event handler gets a row of its own, and runs in a DI scope and a transaction of its own, which also removes its row. It may change data and raise events itself; those go into the outbox in the same transaction.
- **The user.** An event handler runs as the user of the Command, with only the id (`NameIdentifier`) and the name: the roles and other claims may have changed by the time it runs. `ICurrentUser.Id` is the same as in the Command; the handler of an anonymous Command runs anonymously.
- **Failures.** A failed event handler is rolled back and logged, and tried again later, after 2, 4, 8 ... seconds; the other handlers of the event do not run again. `SendAsync` succeeded long before, so the user never sees the failure. After `MaxAttempts` the Dispatcher gives up: the row stays in the outbox with its `Error`, and `NextAttemptAt` empty, until you [deliver it again or remove it](#events-that-were-given-up).
- **Loops.** Events that raise each other through their handlers stop at `MaxDepth`: raising one deeper throws.
- **Time.** A handler gets as long as `LockDuration`. Then its `CancellationToken` is cancelled and it counts as failed, since another instance may claim the row by now: pass the token on to whatever the handler waits for. When the app stops, the token is cancelled too, and the event is given back without counting the attempt.
- **More instances.** Every instance of the app delivers. A row is claimed for `LockDuration`, so one instance delivers it; a handler's transaction removes its row first, so when two instances get the same row anyway, the second one finds it gone and leaves it. Work outside the database, such as an e-mail, happens again when the transaction fails after it: keep it safe to repeat.

`Raise` with a delay delivers an event later, such as a reminder: `events.Raise(new TodoDue(todo.Id), after: TimeSpan.FromDays(1))`. The event waits in the outbox, so it survives a restart, and arrives at most `PollingInterval` late. It cannot be taken back: let its handler check whether it still matters.

An event handler can inject `ICurrentEvent`, with the `Id` of the event and the `Attempt`. The id is the same for every attempt and in every app: pass it on, together with the name of the handler, as the idempotency key of a mail or payment service, so a second attempt does not mail or charge twice.

`Raise` throws in a Request that only reads, outside the Dispatcher, and without `WithEvents`. Change the delivery in `WithEvents`:

| Option | Default | |
|---|---|---|
| `PollingInterval` | 5 seconds | How often the outbox is checked |
| `BatchSize` | 20 | How many rows are claimed at a time |
| `MaxAttempts` | 10 | How often a delivery is tried |
| `RetryDelay` | 2, 4, 8 ... seconds, at most an hour | How long to wait after a failed attempt |
| `LockDuration` | 5 minutes | How long a claimed row stays claimed, and the longest that a handler may run |
| `MaxDepth` | 10 | How deep events may raise each other |
| `RememberReceivedFor` | 7 days | How long an event from a broker is remembered in [the inbox](#the-inbox-table), to skip it when it arrives again |
| `SerializerOptions` | `JsonSerializerOptions.Default` | How events are written as JSON and read back; the rows that wait and the other apps on a broker must understand it too |

### Names

The outbox stores an event under its name, and a message broker routes it by that name. The rows of an event handler, and its queue or subscription, carry the name of the handler. By default a name is the full name of the type, such as `MyApp.Todos.TodoCompleted`: rename or move the type, and the rows that still wait no longer match it. Give an event or a handler a name of its own, and its type can change freely:

```csharp
[EventName("todos.completed")]
public sealed record TodoCompleted(int TodoId) : IEvent;

[EventHandlerName("points.award")]
public sealed class AwardPoints(AppDbContext db, ICurrentUser user) : IEventHandler<TodoCompleted>
```

A name has at most 255 bytes, and no `*` or `#`, which RabbitMQ reads as wildcards. The app refuses to start when two events, or two handlers, share a name.

To change a name, keep the old one as an alias: `[EventName("todos.done", Aliases = ["todos.completed"])]`. An event stored or published under an alias is still delivered. A first `[EventName]` changes the name too, from the full name of the type: keep that as an alias, such as `Aliases = ["MyApp.Todos.TodoCompleted"]`. Handlers work the same way, with `[EventHandlerName("points.grant", Aliases = ["points.award"])]`. With RabbitMQ:

- Change the name of an event first in the apps that receive it, with the old name as an alias, and only then in the app that publishes it: an event published under a name that no queue is bound to is lost.
- A handler with a new name gets a new queue. The queue of each alias is unbound from the handler's events, and what is left in it is still delivered: delete that queue once it is empty, and remove the alias.

### Events that were given up

`IGivenUpEvents` lists the deliveries that failed `MaxAttempts` times, delivers them again, or removes them. Put it in Features, so only an administrator can use it:

```csharp
public static class RetryGivenUpEvents
{
    [Authorize(Roles = "Admin")]
    public sealed record Command : ICommand<int>;

    public sealed class Handler(IGivenUpEvents givenUp) : ICommandHandler<Command, int>
    {
        public Task<int> HandleAsync(Command command, CancellationToken cancellationToken) => givenUp.RetryAllAsync(cancellationToken);
    }
}
```

| Method | |
|---|---|
| `ListAsync(count)` | The oldest deliveries that were given up, each with its `Error`; 100 unless you ask for more |
| `RetryAsync(id)` | Delivers one again, right away and with `MaxAttempts` new attempts |
| `RetryAllAsync()` | Delivers all of them again, such as after a mail server was down |
| `RemoveAsync(id)` | Removes one for good |

The `id` is that of the row, `OutboxMessage.Id`: a delivery is one event for one handler, so the handlers that succeeded do not run again. The calls work on their own connection, outside the transaction of the Command. SQLite lets one connection write at a time, so there such a Command would wait for itself, and fail: call `IGivenUpEvents` outside the Dispatcher instead, after checking the user yourself. The rows hold the contents of the events and their users: show them only to who may see those.

### The outbox table

Every transaction provider stores the outbox in its own database, in the transaction of its Commands. The app refuses to start when `WithEvents` has no outbox.

- **EF Core**: map it with `modelBuilder.AddDispatcherOutbox()` in `OnModelCreating`, and add a migration.
- **Dapper**: create the table `DispatcherOutbox` with the script below. `WithDapperOutboxTable("dispatcher.Outbox")` chooses another name. The SQL works in SQL Server, PostgreSQL, MySQL and SQLite, with parameters that start with `@`.
- **NHibernate**: map it with `configuration.AddDispatcherOutbox()` before `BuildSessionFactory()`, and create the table with the script below. In SQL Server and SQLite, `SchemaUpdate` can create it too; in PostgreSQL and MySQL it chooses types that do not fit.
- **A provider of your own**: implement `IOutbox`, working in the transaction of your provider, and choose it with `WithOutbox<TOutbox>()`. `ReleaseAsync` is optional: without it, what was claimed when the app stops waits until its claim passes. `GetStatusAsync` is only needed for the health check, and the three `GivenUp` methods only for `IGivenUpEvents`: without them, those throw a `NotSupportedException`.

For SQL Server. In PostgreSQL, use `uuid`, `varchar`, `text` for the payload and `timestamptz`; in MySQL, `char(36)`, `varchar`, `longtext` for the payload and `datetime(6)`:

```sql
CREATE TABLE DispatcherOutbox (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    EventId uniqueidentifier NOT NULL,
    EventType nvarchar(500) NOT NULL,
    Payload nvarchar(max) NOT NULL,
    Handler nvarchar(500) NULL,
    UserId nvarchar(450) NULL,
    UserName nvarchar(256) NULL,
    Depth int NOT NULL,
    CreatedAt datetime2 NOT NULL,
    Attempts int NOT NULL,
    NextAttemptAt datetime2 NULL,
    Error nvarchar(2000) NULL,
    TraceParent nvarchar(100) NULL
);
CREATE INDEX IX_DispatcherOutbox_NextAttemptAt ON DispatcherOutbox (NextAttemptAt);
CREATE INDEX IX_DispatcherOutbox_EventId_Handler ON DispatcherOutbox (EventId, Handler);
```

### The inbox table

Only for an app that gets its events through a message broker: RabbitMQ or Azure Service Bus. A broker may bring an event twice, such as after a lost connection, even when its handler has run already. The inbox remembers which events arrived for which handler, for `RememberReceivedFor`, so the second one is skipped. Without it, an event is only recognized while it waits in the outbox, and a late duplicate runs its handler again.

- **EF Core**: `modelBuilder.AddDispatcherOutbox().AddDispatcherInbox()`, and add a migration.
- **Dapper**: create the table with the script below, and call `WithDapperInboxTable()` after `WithDapper`.
- **NHibernate**: `configuration.AddDispatcherOutbox().AddDispatcherInbox()`, and create the table with the script below, or in SQL Server and SQLite with `SchemaUpdate`.
- **A provider of your own**: implement `RemembersReceived`, `HasReceivedAsync`, `ReceiveAsync` and `ForgetReceivedAsync` of `IOutbox`.

```sql
CREATE TABLE DispatcherInbox (
    EventId uniqueidentifier NOT NULL,
    Handler nvarchar(400) NOT NULL,
    ReceivedAt datetime2 NOT NULL,
    PRIMARY KEY (EventId, Handler)
);
CREATE INDEX IX_DispatcherInbox_ReceivedAt ON DispatcherInbox (ReceivedAt);
```

### RabbitMQ

With `Net.Dispatcher.RabbitMQ`, the events travel through RabbitMQ, so other apps get them too:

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

The outbox then holds one row per event. The Dispatcher publishes it to the durable topic exchange `net.dispatcher.events`, with the name of the event as the routing key, and removes the row once RabbitMQ confirms it. Each event handler of the app gets a durable queue of its own: `QueuePrefix` and the name of the handler, bound to the events it handles, under their aliases too. What arrives there goes into the outbox, and from there to the handler, as without RabbitMQ: the outbox retries a failed handler, not RabbitMQ.

- The instances of one app share its queues, so one of them handles each event. Another app on the same exchange, with its own `QueuePrefix`, gets every event too.
- The body is the event as JSON. The event's id is the message id; the user, the depth and the trace travel in headers. Another app reads the event into a type with the same name: give the event an `[EventName]`, and each app a type of its own.
- RabbitMQ may bring an event twice. With [the inbox table](#the-inbox-table) the second one is skipped; without it, only while the first waits in the outbox.
- An app publishes its first event only once its own queues exist. The queues of another app exist once that one has started for the first time: an event published before then does not reach them.
- After a lost connection, or when someone deletes a queue, the app sets up its queues and consumers again within seconds. It does that itself, so the automatic recovery of RabbitMQ.Client stays off.
- A queue keeps the bindings of events that its handler no longer handles, since another version of the app may still run. Such an event is logged, tried and given up: remove its binding in RabbitMQ once no version handles it anymore.
- A message that is no event of Net.Dispatcher is rejected, and goes to the dead-letter exchange of its queue, if it has one: `options.QueueArguments["x-dead-letter-exchange"] = "dead-letters"`. RabbitMQ cannot change the arguments of a queue that exists already: the app uses it as it is, and logs a warning. Set a policy in RabbitMQ for those.
- `QueueArguments` can also make the queues quorum queues, with `["x-queue-type"] = "quorum"`. RabbitMQ 4 drops a message of a quorum queue after 20 redeliveries, so an event may get lost while the database is down for long: raise `x-delivery-limit`, or set a dead-letter exchange.
- `ConfigureConnection` changes the `ConnectionFactory`, such as for a client certificate: `options.ConfigureConnection = factory => factory.Ssl.CertPath = "client.pfx"`.

### Azure Service Bus

With `Net.Dispatcher.AzureServiceBus`, the events travel through a topic of Azure Service Bus instead, in the Standard or Premium tier:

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

It works as with RabbitMQ: the outbox publishes to the topic, and each event handler has a subscription of its own, named after `SubscriptionPrefix` and the handler, with a rule for each event it handles. What arrives there goes into the outbox, and from there to the handler.

- The app creates the topic, the subscriptions and the rules, which needs the role Azure Service Bus Data Owner. With `CreateEntities = false`, you create them, and the app needs only the roles to send and to receive. After you rename a handler, remove the rules of its old subscription yourself; what is left in it is still delivered.
- Azure allows 50 characters for the name of a subscription. Of a longer name the end is kept, with a hash behind it; `options.SubscriptionOf(handler)` returns it. An `[EventHandlerName]` keeps it short.
- An event may arrive twice: use [the inbox table](#the-inbox-table).
- A message that is no event of Net.Dispatcher goes to the dead-letter queue of its subscription. So does an event that could not be stored `MaxDeliveryCount` times, 1000 by default.

All options are in the [readme of the package](src/Net.Dispatcher.AzureServiceBus/README.md).

### Health checks

Add the events to the health checks of the app:

```csharp
builder.Services.AddHealthChecks()
    .AddDispatcherOutbox()
    .AddDispatcherRabbitMq(); // or .AddDispatcherAzureServiceBus()

app.MapHealthChecks("/health");
```

- **`AddDispatcherOutbox`** fails when an event is more than `MaxDelay` late, 1 minute by default on top of the `PollingInterval`; when the Dispatcher gave up on more than `MaxGivenUp` deliveries, 0 by default; and when the outbox cannot be read. An event that waits for its next attempt after a failure is not late. Change both with `AddDispatcherOutbox(options => options.MaxGivenUp = 10)`.
- **`AddDispatcherRabbitMq`** and **`AddDispatcherAzureServiceBus`** fail when the broker does not answer on the connection of the app.

A failed check reports `Degraded`, which the endpoint answers with 200: the app still serves its users, and the events wait in the outbox, so a load balancer need not take the app out. Pass `failureStatus: HealthStatus.Unhealthy` for a 503. The data of the outbox check holds the numbers `waiting`, `late_seconds` and `given_up`, never the contents of an event.

## A Feature

```csharp
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Net.Dispatcher;

public static class CreateTodo
{
    [Authorize]
    public sealed record Command(string Title) : ICommand<Response>;

    public sealed record Response(int Id);

    public sealed class Validator : AbstractValidator<Command>
    {
        public Validator() => RuleFor(command => command.Title).NotEmpty().MaximumLength(200);
    }

    public sealed class Handler(AppDbContext db) : ICommandHandler<Command, Response>
    {
        public async Task<Response> HandleAsync(Command command, CancellationToken cancellationToken)
        {
            var todo = new Todo(command.Title);
            db.Todos.Add(todo);

            // Only for the generated id: the Dispatcher saves and commits after the Handler.
            await db.SaveChangesAsync(cancellationToken);
            return new Response(todo.Id);
        }
    }
}
```

| Request | Handler | Transaction |
|---|---|---|
| `IRequest<TResponse>`: only reads | `IRequestHandler<TRequest, TResponse>` | None |
| `ICommand<TResponse>`: changes state, gives something back | `ICommandHandler<TCommand, TResponse>` | Yes |
| `ICommand`: changes state, gives nothing back | `ICommandHandler<TCommand>` | Yes |

A component sends it:

```razor
@inject IDispatcher Dispatcher

@code {
    private async Task CreateAsync(string title)
    {
        var created = await Dispatcher.SendAsync(new CreateTodo.Command(title));
    }
}
```

In a Web API, an [endpoint](#endpoints) sends it: `app.MapPost<CreateTodo.Command>("/todos")`.

## Endpoints

A Web API maps a Request to an endpoint in one line:

```csharp
app.MapGet<GetTodos.Request>("/todos");
app.MapPost<CreateTodo.Command>("/todos");

var todo = app.MapGroup("/todos/{id}").WithTags("Todos");
todo.MapGet<GetTodo.Request>("");
todo.MapPut<RenameTodo.Command>("/title");
todo.MapDelete<DeleteTodo.Command>("");
```

| Method | Sends | Reads the Request from |
|---|---|---|
| `MapGet` | A Request that only reads | The route and the query string |
| `MapPost` | A Command, or a Request that reads with more than fits in a query string | The JSON body, and the route |
| `MapPut`, `MapPatch` | A Command | The JSON body, and the route |
| `MapDelete` | A Command | The route and the query string |

- **The route wins from the body**: `PUT /todos/5/title` renames todo 5, whatever `id` its body holds. A Command that is in the route completely needs no body.
- **The answer** is 200 with the Response, or 204 for a Command without one. A rejected Request becomes ProblemDetails, as [Rejected Requests](#rejected-requests) shows.
- **The Request's `[Authorize]` protects it**, so the endpoint needs no authorization of its own. An anonymous user is challenged by the authentication scheme of the app, or by those of the `[Authorize]` and its policy.
- **OpenAPI** describes the parameters, the body, the Response and every ProblemDetails answer, with `builder.Services.AddOpenApi()`.
- **The header `Idempotency-Key`** makes a Command run once, with [`WithIdempotency`](#a-command-that-arrives-twice).

Each returns the `RouteHandlerBuilder` of ASP.NET Core, for `WithTags`, `RequireRateLimiting` and the like. They need `options.UseRequestScope()`. For anything else, such as a file or a `201` with a `Location`, write the endpoint yourself:

```csharp
app.MapPost("/todos", async (CreateTodo.Command command, IDispatcher dispatcher, CancellationToken cancellationToken) =>
{
    var created = await dispatcher.SendAsync(command, cancellationToken);
    return TypedResults.Created($"/todos/{created.Id}", created);
});
```

## A Command that arrives twice

A user clicks twice, or a client gets no answer and sends its Command again. With `WithIdempotency`, a Command with an idempotency key runs once: the second time, the Dispatcher returns the stored Response of the first, without running the Handler.

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithEntityFrameworkCore<AppDbContext>()
    .WithIdempotency();
```

The key comes from the Command, such as an id that the form creates when it opens:

```csharp
[Authorize]
public sealed record Command(Guid FormId, decimal Amount) : ICommand<Response>, IIdempotentCommand
{
    string? IIdempotentCommand.IdempotencyKey => FormId.ToString();
}
```

or, for every Command with an [endpoint](#endpoints), from the header `Idempotency-Key`, when the client sends one.

- The key belongs to the user and the type of the Command: another user, or another Command, may use the same one. Anonymous users share theirs, so let them use keys that nobody can guess. A user who signed in needs the claim `ClaimTypes.NameIdentifier`, by which the Dispatcher tells users apart; without it, a Command with a key throws.
- The same key with other contents is a `ConflictException`.
- The Dispatcher checks the authorization every time, before it returns a stored Response.
- A Command that failed is not remembered: it runs again. Of two that run at the same time, one commits, and the other gets its Response.
- A Command is remembered for `RememberFor`, a day by default: `.WithIdempotency(options => options.RememberFor = TimeSpan.FromDays(7))`.
- The Command and its Response must be readable and writable as JSON. The Response is stored as it is: keep secrets out of it.

What was handled is stored in the transaction of the Command, in a table of its own:

- **EF Core**: `modelBuilder.AddDispatcherIdempotency()` in `OnModelCreating`, and add a migration.
- **Dapper**: create the table with the script below; `WithDapperIdempotencyTable` chooses another name.
- **NHibernate**: `configuration.AddDispatcherIdempotency()`, and create the table with the script below, or in SQL Server and SQLite with `SchemaUpdate`.
- **A provider of your own**: implement `IIdempotencyStore`, and choose it with `WithIdempotencyStore<TStore>()`.

```sql
CREATE TABLE DispatcherHandledCommands (
    Id nvarchar(64) NOT NULL PRIMARY KEY,
    RequestHash nvarchar(64) NOT NULL,
    Response nvarchar(max) NULL,
    HandledAt datetime2 NOT NULL
);
CREATE INDEX IX_DispatcherHandledCommands_HandledAt ON DispatcherHandledCommands (HandledAt);
```

## Caching

A Request that only reads can keep its Response in the `HybridCache` of .NET: in memory, and in Redis or another `IDistributedCache` when the app has one. While it is there, the same Request gets it without a Handler or a database.

```shell
dotnet add package Microsoft.Extensions.Caching.Hybrid
```

```csharp
builder.Services.AddHybridCache();
```

```csharp
[Authorize]
public sealed record Request(int ListId) : IRequest<Response>, ICachedRequest
{
    TimeSpan ICachedRequest.CacheFor => TimeSpan.FromMinutes(5);
    IEnumerable<string> ICachedRequest.CacheTags => ["todos", $"list:{ListId}"];
}
```

A Command that changes the data says so in its Handler, and the next Request reads it again:

```csharp
public sealed class Handler(AppDbContext db, ICachedResponses cachedResponses) : ICommandHandler<Command>
{
    public async Task HandleAsync(Command command, CancellationToken cancellationToken)
    {
        var todo = await db.Todos.SingleAsync(todo => todo.Id == command.Id, cancellationToken);
        todo.Complete();
        cachedResponses.Forget($"list:{todo.ListId}");
    }
}
```

- Every user has Responses of their own, and so has every culture. When the Response is the same for everyone, let the users share it with `bool ICachedRequest.IsSameForEveryUser => true;`. Do that only for a Handler that does not look at the user in any way, not even through a query filter of the `DbContext`.
- Users are told apart by `ICurrentUser.Id`. For someone who signed in but has no such claim, nothing is cached.
- Authorization and validation run every time. Your own [pipeline steps](#the-pipeline) and the Handler run only when the Response is not cached.
- When a claim or role of a user changes, their cached Responses stay until they expire. The Dispatcher does check whether they may still send the Request.
- `Forget` works after the commit, and a Response that was being read at that moment is not kept, so the old data does not come back. An [event handler](#events) may call it too.
- With several servers, `Forget` reaches the memory of the server it runs on and the distributed cache, but not the other servers: they may give the old Response until `CacheFor` is over, so keep it short.
- A Request is recognized by its JSON: whatever its Response depends on must be in there, so no property with `[JsonIgnore]`, and no property whose type is a base class of what it holds. The Response must be readable and writable as JSON.
- Of several equal Requests at the same time, one runs its Handler, and the others wait for its Response. A failure is not cached.
- A new build does not use the Responses that an older one cached.

## Rules

- **Every Request states its authorization.** A Request without `[Authorize]` or `[AllowAnonymous]` stops the app at startup. A missing attribute never quietly means "allowed". With a provider of your own, that provider decides for every Request instead.
- **A Handler or validator never sends another Request.** The Dispatcher throws when it does. Share logic through a Query, an entity method or a service, not through another Feature.
- **A Handler does not commit.** It may save when it needs a generated value; that stays inside the transaction, and an exception afterwards still rolls everything back.
- **An event handler never sends a Request.** It runs after the Command, outside the pipeline: it does its work itself, or through a service.

### In the editor

The Dispatcher checks the first rule, and that every Request has one Handler, when the app starts. With `Net.Dispatcher.Analyzers` you see it while you type, and as a warning in the build:

```shell
dotnet add package Net.Dispatcher.Analyzers
```

| Rule | Reports |
|---|---|
| `DISP001`, `DISP002` | A Request without a Handler, or with more than one |
| `DISP003` | A Request without `[Authorize]` or `[AllowAnonymous]` |
| `DISP004` | A Handler, a validator, an authorizer or an event handler that injects `IDispatcher` |
| `DISP005` | An event without a handler in the project, as a suggestion |

Its [readme](src/Net.Dispatcher.Analyzers/README.md) explains each of them.

## Rejected Requests

| Exception | Thrown when |
|---|---|
| `InvalidRequestException` | A validator rejects the Request; `Errors` holds a `ValidationError` per problem |
| `ForbiddenException` | The current user may not send it: the authorization provider or an authorizer of the Request said no |
| `NotFoundException` | A Handler throws it when what the Request refers to does not exist |
| `ConflictException` | Someone else changed the data in the meantime, or a Handler throws it, such as for an order that was shipped already |

EF Core and NHibernate find out that data changed through a concurrency token, such as a `rowversion` column: `WithEntityFrameworkCore` turns the `DbUpdateConcurrencyException` of saving a Command into a `ConflictException`, and `WithNHibernate` the `StaleStateException`. With Dapper, a Handler throws it itself, when its `UPDATE ... WHERE Version = @Version` changed no row.

In a Web API, `AddDispatcherProblemDetails` with `app.UseExceptionHandler()` turns them into ProblemDetails responses:

| Exception | Response |
|---|---|
| `InvalidRequestException` | 400, with the errors per field in `errors` |
| `ForbiddenException` | 401 for an anonymous user, 403 otherwise; the response does not name the Request |
| `NotFoundException` | 404, with the exception's message in `detail` |
| `ConflictException` | 409, with the exception's message in `detail` |
| Any other | 500, from the exception middleware |

The Dispatcher logs other exceptions as errors and marks them, so an error boundary can skip logging them a second time:

```csharp
if (!LoggedExceptions.Contains(exception))
{
    logger.LogError(exception, "Unhandled exception in a component.");
}
```

In a Web API, `AddDispatcherProblemDetails` does this for the exception middleware.

## Forms

For Blazor. `DispatcherValidation` shows the validators' errors on the fields of an `EditForm` whose model is the Request. It validates a field when it changes, through `IDispatcher.ValidateAsync`, and puts the errors of a rejected submit on the fields. An error of `Address.Street` or `Lines[0].Amount` finds the field of that object; one that belongs to no field shows in a `ValidationSummary`.

```razor
@using Net.Dispatcher.Forms

<EditForm Model="command" OnSubmit="CreateAsync">
    <DispatcherValidation @ref="validation" />
    <InputText @bind-Value="command.Title" />
    <ValidationMessage For="() => command.Title" />
    <button type="submit">Add</button>
</EditForm>

@code {
    private CreateTodo.Command command = new();
    private DispatcherValidation validation = null!;

    private async Task CreateAsync()
    {
        var created = await validation.SubmitAsync(() => Dispatcher.SendAsync(command));
        if (created is null) return; // invalid: the errors are on the fields
    }
}
```

For this, the Command has settable properties instead of a positional constructor.

## The pipeline

Every Request runs through these steps, outermost first:

1. **Diagnostics**: a log, a span and a measurement, with name, duration and outcome.
2. **Authorization**: the provider, by default the `[Authorize]` policies and roles or `[AllowAnonymous]`, then every `IRequestAuthorizer<TRequest>`.
3. **Idempotency**: a Command that was [handled before](#a-command-that-arrives-twice) with the same key ends here, with its stored Response.
4. **Validation**: every `IRequestValidator<TRequest>`, FluentValidation Validators included, and every `IValidationProvider`.
5. **Caching**: a Request whose Response is [cached](#caching) ends here. After a Command, the Responses it changed are forgotten.
6. **Transaction**: for a Command, through the provider you chose; its events, and its idempotency key, are stored in that transaction.
7. Your own steps, in the order you add them.

A step of your own implements `IPipelineStep<TRequest, TResponse>` as an open generic class:

```csharp
public sealed class AuditStep<TRequest, TResponse>(ICurrentUser user, ILogger<AuditStep<TRequest, TResponse>> logger)
    : IPipelineStep<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken)
    {
        logger.LogInformation("{User} sends {Request}", user.Id, typeof(TRequest).Name);
        return await next();
    }
}
```

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly, options => options.AddStep(typeof(AuditStep<,>)))
    .WithEntityFrameworkCore<AppDbContext>();
```

It runs after authorization and validation, and inside the transaction of a Command.

## Tracing and metrics

The Dispatcher reports a span of every Request and of every delivery of an event, and three histograms, for OpenTelemetry. Without a listener they cost next to nothing. Add them where you set up OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(DispatcherTelemetry.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(DispatcherTelemetry.MeterName));
```

- **A Request** gets a span named after it, such as `CompleteTodo.Command`, with `dispatcher.request.kind` (`command` or `query`) and `dispatcher.outcome`: `success`, `invalid`, `forbidden`, `not_found`, `conflict` or `failed`. Only a failure marks the span as an error, with its exception and `error.type`: a rejection is an answer to the user. For a Request that is cached, `dispatcher.request.cached` says whether its Response came from the cache.
- **An event** carries the trace in which it was raised: the outbox stores it in the column `TraceParent`, and a message broker in the header or property `traceparent`. The span of each handler, named after the handler's type, is a child of the span that raised the event, also when it runs later, after a retry, or in another app. With a message broker, a `publish` span and a `receive` span come in between, with the OpenTelemetry messaging tags.
- **The histograms**, in seconds: `dispatcher.request.duration` by Request, kind and outcome; `dispatcher.event.delivery.duration` by event, destination (the handler, or `publisher`) and outcome (`success`, `retry`, `gave_up` or `delivered_elsewhere`); and `dispatcher.event.delivery.delay`, how long an event waited in the outbox before an attempt to deliver it began, the delay it was raised with included.

Like the logs, spans and measurements never hold the contents of a Request or an event.

## Testing

`Net.Dispatcher.Testing` has a dispatcher for the test of a component or an endpoint, with bUnit for example. It answers what the test says, and keeps what was sent:

```csharp
var dispatcher = context.Services.AddFakeDispatcher();
dispatcher.Answer((GetTodos.Request request) => new GetTodos.Response([new(1, "Milk")]));
dispatcher.Invalidate<CreateTodo.Command>(new ValidationError("Title", "Title is required."));

// Render the component and click, then:
Assert.Equal(new CompleteTodo.Command(1), Assert.Single(dispatcher.SentOf<CompleteTodo.Command>()));
```

`FakeEvents`, `FakeCachedResponses` and `FakeCurrentUser` are for the test of a Handler on its own. To test a Feature with its validators, its authorization and its transaction, send its Request through the real Dispatcher. More in the [readme of the package](src/Net.Dispatcher.Testing/README.md).

## Upgrading from 0.11

- **An event handler** that runs longer than `LockDuration`, 5 minutes by default, is cancelled and tried again later. Before, another instance could start it a second time meanwhile. Raise `LockDuration` for longer work.
- **A handler of an interface or an abstract class of events** stops the app at the start: it never got an event.
- **RabbitMQ**: the app restores a lost connection itself, and turns off the automatic recovery of RabbitMQ.Client, also when `ConfigureConnection` turns it on.

## Upgrading from 0.10

0.11 closes gaps in the authorization. Check these before you upgrade:

- **Attributes with a requirement of their own**, with `IAuthorizationRequirementData`, now count. Before, `[MinimumAge(18)]` on a Request let every user through who had signed in.
- **An authorizer or validator for an interface or a base class** now runs for every Request that has it, and so does a generic one. Before, it never ran. Remove a registration of such a generic class that you wrote yourself.
- **A Command with an idempotency key** throws for a user who signed in without a `ClaimTypes.NameIdentifier` claim. Before, such users shared their keys, and could get each other's Response.
- **An endpoint** now also uses the authentication schemes of a policy and of the default policy.
- **A second call of `AddDispatcher`** throws, since it replaced the transactions of the first one without a word. Use `options.AddAssembly(assembly)`.

## Upgrading from 0.7

- A Command whose row changed in the meantime now fails with a `ConflictException` instead of the `DbUpdateConcurrencyException` of EF Core or the `StaleStateException` of NHibernate, which is its `InnerException`. Change a `catch` around `SendAsync` that expects those.
- Such a conflict counts as a rejection, like a `NotFoundException`: it is logged as information, and not as an error.

## Upgrading from 0.5

0.6 adds the column `TraceParent` to the outbox, so traces go on in the event handlers. Until the table has it, storing an event fails:

- **EF Core**: add a migration.
- **Dapper and NHibernate**: `ALTER TABLE DispatcherOutbox ADD TraceParent nvarchar(100) NULL;`, or `SchemaUpdate` for NHibernate.

The rows that already wait are delivered as before, outside a trace. An `[EventName]` or `[EventHandlerName]` on a type that already has rows or a queue changes its name: keep the full name of its type as an alias, as [Names](#names) shows.

## Upgrading from 0.1

0.3 moved EF Core and FluentValidation out of `Net.Dispatcher`:

1. Add `Net.Dispatcher.EntityFrameworkCore` and `Net.Dispatcher.FluentValidation`.
2. Replace `AddDispatcher<AppDbContext>(assembly)` with `AddDispatcher(assembly).WithEntityFrameworkCore<AppDbContext>().WithFluentValidation()`.
3. Catch `InvalidRequestException` where you caught `FluentValidation.ValidationException`. `IDispatcher.ValidateAsync` returns its list of `ValidationError` instead of a `ValidationResult`.

## License

MIT
