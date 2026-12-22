# Net.Dispatcher

A dispatcher for Blazor Server apps and Web APIs that put every use case in a Feature: a Request, its Handler and, optionally, its Validator. A component or an endpoint sends the Request through `IDispatcher`, and the Dispatcher:

- runs every Request in the right DI scope: in Blazor Server a scope of its own, in a Web API the scope of the HTTP request;
- checks the Request's `[Authorize]` or `[AllowAnonymous]`;
- runs its FluentValidation Validators;
- runs a Command in an EF Core transaction, saves and commits it; a Request that only reads gets a DbContext that does not track changes;
- logs the name and duration of every Request, never its contents.

The app refuses to start when a Request has no Handler, more than one, or no authorization attribute.

## Which DI scope

**Blazor Server**, the default. A component lives in the scope of its circuit, which lasts as long as the user's connection: often hours. A scoped DbContext injected there is shared by every event handler on the page, is not thread-safe, and fills up with stale entities. The Dispatcher creates a scope for every `SendAsync`, resolves the Handler, the Validators and the DbContext in it, and disposes it afterwards. It copies the user from the circuit's `AuthenticationStateProvider` into `ICurrentUser` in that scope.

**A Web API**, with `UseRequestScope()`. The scope of an HTTP request already ends with the request, so the Dispatcher creates none: every Request runs in the scope of the HTTP request, and the Requests of one HTTP request share its DbContext. `ICurrentUser` is the user of `HttpContext.User`, or anonymous outside an HTTP request. The Dispatcher leaves that DbContext as it found it: a Request that only reads restores its tracking behaviour, and a failed Command forgets the changes that were rolled back. Send the Requests of one HTTP request one after another, not in parallel: a DbContext is not thread-safe.

## Install

```shell
dotnet add package Net.Dispatcher
```

It needs .NET 10, EF Core 10 or later and FluentValidation 12 or later.

```csharp
builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddAuthorization();
builder.Services.AddDispatcher<AppDbContext>(typeof(Program).Assembly);
```

`AddDispatcher` registers every Handler and Validator in the assembly, and every class whose name ends in `Query`. `AppDbContext` is the DbContext in which a Command runs its transaction.

For a Web API:

```csharp
builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddAuthorization();
builder.Services.AddDispatcher<AppDbContext>(typeof(Program).Assembly, options => options.UseRequestScope());
builder.Services.AddDispatcherProblemDetails();

var app = builder.Build();
app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
```

`AddDispatcherProblemDetails` turns rejected Requests into ProblemDetails responses: see [Rejected Requests](#rejected-requests).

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
| `IRequest<TResponse>`: only reads | `IRequestHandler<TRequest, TResponse>` | None; the DbContext does not track changes |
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

- **Every Request states its authorization.** A Request without `[Authorize]` or `[AllowAnonymous]` stops the app at startup. A missing attribute never quietly means "allowed".
- **A Handler or Validator never sends another Request.** The Dispatcher throws when it does. Share logic through a Query, an entity method or a service, not through another Feature.
- **A Handler does not commit.** It may call `SaveChangesAsync` when it needs a generated value; that stays inside the transaction, and an exception afterwards still rolls everything back.

## Rejected Requests

| Exception | Thrown when |
|---|---|
| `FluentValidation.ValidationException` | A Validator rejects the Request |
| `ForbiddenException` | The current user may not send it |
| `NotFoundException` | A Handler throws it when what the Request refers to does not exist |

In a Web API, `AddDispatcherProblemDetails` with `app.UseExceptionHandler()` turns them into ProblemDetails responses:

| Exception | Response |
|---|---|
| `ValidationException` | 400, with the errors per field in `errors` |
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

For Blazor. `DispatcherValidation` shows the Validator's errors on the fields of an `EditForm` whose model is the Request. It validates a field when it changes, through `IDispatcher.ValidateAsync`, and puts the errors of a rejected submit on the fields.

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
2. **Authorization**: `[Authorize]` policies and roles, or `[AllowAnonymous]`.
3. **Validation**: every `IValidator<TRequest>`.
4. **Transaction**: for a Command, begin, save and commit.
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
builder.Services.AddDispatcher<AppDbContext>(typeof(Program).Assembly, options => options.AddStep(typeof(AuditStep<,>)));
```

It runs after authorization and validation, and inside the transaction of a Command.

## License

MIT
