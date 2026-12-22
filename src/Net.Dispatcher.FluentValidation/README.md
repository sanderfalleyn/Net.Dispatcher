# Net.Dispatcher.FluentValidation

Runs the FluentValidation Validators of every [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher) Request before its Handler. It registers every Validator in the assembly of `AddDispatcher`, such as the Validator nested in a Feature.

```shell
dotnet add package Net.Dispatcher.FluentValidation
```

```csharp
builder.Services.AddDispatcher(typeof(Program).Assembly)
    .WithFluentValidation();
```

```csharp
public static class CreateTodo
{
    [Authorize]
    public sealed record Command(string Title) : ICommand<Response>;

    public sealed class Validator : AbstractValidator<Command>
    {
        public Validator() => RuleFor(command => command.Title).NotEmpty().MaximumLength(200);
    }

    // The Response and the Handler.
}
```

An invalid Request is rejected with Net.Dispatcher's `InvalidRequestException`, which holds the errors per property. A FluentValidation `ValidationException` that a Handler throws, for instance from `ValidateAndThrowAsync`, becomes an `InvalidRequestException` too.

It depends on Net.Dispatcher and FluentValidation 12 or later. More in the [Net.Dispatcher README](https://github.com/sanderfalleyn/Net.Dispatcher#readme).
