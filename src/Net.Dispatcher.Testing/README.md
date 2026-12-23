# Net.Dispatcher.Testing

Fakes for the tests of an app with [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher), for any test framework.

```shell
dotnet add package Net.Dispatcher.Testing
```

## A component or an endpoint

`FakeDispatcher` answers what the test says, and keeps what was sent. With [bUnit](https://bunit.dev):

```csharp
[Fact]
public void Shows_the_todos_and_completes_one()
{
    using var context = new BunitContext();
    var dispatcher = context.Services.AddFakeDispatcher();
    dispatcher.Answer((GetTodos.Request request) => new GetTodos.Response([new(1, "Milk")]));

    var page = context.Render<TodosPage>();
    page.Find("button.complete").Click();

    Assert.Equal(new CompleteTodo.Command(1), Assert.Single(dispatcher.SentOf<CompleteTodo.Command>()));
}
```

| | |
|---|---|
| `Answer((GetTodo.Request request) => ...)` | The Response of a Request |
| `AnswerAsync((GetTodo.Request request) => task)` | The Response once the task completes, to see what a component shows while it waits |
| `Reject<CreateTodo.Command>(new ConflictException())` | Sending it throws that exception |
| `Invalidate<CreateTodo.Command>(new ValidationError("Title", "Title is required."))` | A form shows these errors, and sending it throws an `InvalidRequestException` |
| `Sent`, `SentOf<CreateTodo.Command>()` | What was sent |

A Command without a Response succeeds by default. Any other Request without an answer throws an exception that says so. The fake runs no Handler, no validator and no authorization.

## A Handler

`FakeEvents` keeps the events that a Handler raises, and `FakeCurrentUser` is its user:

```csharp
var events = new FakeEvents();
var handler = new CompleteTodo.Handler(db, events, FakeCurrentUser.SignedIn("user-1", "Admin"));

await handler.HandleAsync(new CompleteTodo.Command(1), CancellationToken.None);

Assert.Equal(new TodoCompleted(1), Assert.Single(events.RaisedOf<TodoCompleted>()));
```

`Raised` also holds the delay of each event. `FakeCachedResponses` keeps the tags that a Handler forgets. To test a Feature with its validators, its authorization and its transaction, send its Request through the real Dispatcher instead.

It depends only on Net.Dispatcher. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#readme).
