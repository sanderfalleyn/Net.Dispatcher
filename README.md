# Net.Dispatcher

A dispatcher for Blazor Server apps and Web APIs that put every use case in a Feature: a Request, its Handler and, optionally, its Validator. A component or an endpoint sends the Request through `IDispatcher`, and the Dispatcher:

- runs every Request in the right DI scope: in Blazor Server a scope of its own, in a Web API the scope of the HTTP request;
- checks who may send the Request: its `[Authorize]` or `[AllowAnonymous]`, or a provider of your own, and authorizers that look at its data;
- runs its validators, such as FluentValidation Validators, and validation providers of your own;
- runs a Command in a transaction of the database library you choose, saves and commits it: EF Core, Dapper or NHibernate;
- logs the name and duration of every Request, never its contents.

The app refuses to start when a Request has no Handler, more than one, or no authorization attribute (unless a provider of your own authorizes instead).

## Packages

`Net.Dispatcher` itself has no package dependencies: not on FluentValidation, nor on any database library. The other packages are optional; add only those of the libraries you use:

| Package | Adds | Depends on |
|---|---|---|
| `Net.Dispatcher` | The Dispatcher, the pipeline, authorization, validation, Blazor forms and ProblemDetails | No packages: only ASP.NET Core, which comes with .NET |
| `Net.Dispatcher.EntityFrameworkCore` | `WithEntityFrameworkCore<TDbContext>()` | EF Core 10 or later |
| `Net.Dispatcher.Dapper` | `WithDapper(...)` and `DbSession`, for Dapper or plain ADO.NET | Nothing: not even Dapper |
| `Net.Dispatcher.NHibernate` | `WithNHibernate()` | NHibernate 5.5.2 or later |
| `Net.Dispatcher.FluentValidation` | `WithFluentValidation()` | FluentValidation 12 or later |

Every package brings `Net.Dispatcher` with it. They all need .NET 10.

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

`AddDispatcher` registers every Handler and every `IRequestValidator<TRequest>` in the assembly, and every class whose name ends in `Query`. It returns a builder on which you choose the [transactions](#transactions) and the [validation](#validation).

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

`[Authorize]` takes the policies, roles and schemes of ASP.NET Core, which the Dispatcher checks through `IAuthorizationService`; register them with `AddAuthorization()`. It passes the Request as the resource, so a resource-based `AuthorizationHandler<TRequirement, TRequest>` of a policy can look at its data.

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

An endpoint of a Web API sends it the same way:

```csharp
app.MapPost("/todos", async (CreateTodo.Command command, IDispatcher dispatcher, CancellationToken cancellationToken) =>
    TypedResults.Ok(await dispatcher.SendAsync(command, cancellationToken)));
```

The Request's `[Authorize]` is what protects it, so the endpoint needs no authorization of its own.

## Rules

- **Every Request states its authorization.** A Request without `[Authorize]` or `[AllowAnonymous]` stops the app at startup. A missing attribute never quietly means "allowed". With a provider of your own, that provider decides for every Request instead.
- **A Handler or validator never sends another Request.** The Dispatcher throws when it does. Share logic through a Query, an entity method or a service, not through another Feature.
- **A Handler does not commit.** It may save when it needs a generated value; that stays inside the transaction, and an exception afterwards still rolls everything back.

## Rejected Requests

| Exception | Thrown when |
|---|---|
| `InvalidRequestException` | A validator rejects the Request; `Errors` holds a `ValidationError` per problem |
| `ForbiddenException` | The current user may not send it: the authorization provider or an authorizer of the Request said no |
| `NotFoundException` | A Handler throws it when what the Request refers to does not exist |

In a Web API, `AddDispatcherProblemDetails` with `app.UseExceptionHandler()` turns them into ProblemDetails responses:

| Exception | Response |
|---|---|
| `InvalidRequestException` | 400, with the errors per field in `errors` |
| `ForbiddenException` | 401 for an anonymous user, 403 otherwise; the response does not name the Request |
| `NotFoundException` | 404, with the exception's message in `detail` |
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

For Blazor. `DispatcherValidation` shows the validators' errors on the fields of an `EditForm` whose model is the Request. It validates a field when it changes, through `IDispatcher.ValidateAsync`, and puts the errors of a rejected submit on the fields.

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

1. **Logging**: name, duration and outcome.
2. **Authorization**: the provider, by default the `[Authorize]` policies and roles or `[AllowAnonymous]`, then every `IRequestAuthorizer<TRequest>`.
3. **Validation**: every `IRequestValidator<TRequest>`, FluentValidation Validators included, and every `IValidationProvider`.
4. **Transaction**: for a Command, through the provider you chose.
5. Your own steps, in the order you add them.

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

## Upgrading from 0.1

0.3 moved EF Core and FluentValidation out of `Net.Dispatcher`:

1. Add `Net.Dispatcher.EntityFrameworkCore` and `Net.Dispatcher.FluentValidation`.
2. Replace `AddDispatcher<AppDbContext>(assembly)` with `AddDispatcher(assembly).WithEntityFrameworkCore<AppDbContext>().WithFluentValidation()`.
3. Catch `InvalidRequestException` where you caught `FluentValidation.ValidationException`. `IDispatcher.ValidateAsync` returns its list of `ValidationError` instead of a `ValidationResult`.

## License

MIT
