# Net.Dispatcher.Analyzers

Shows the mistakes that keep an app with [Net.Dispatcher](https://www.nuget.org/packages/Net.Dispatcher) from starting while you type, in Visual Studio, Rider and VS Code, and as warnings in the build.

```shell
dotnet add package Net.Dispatcher.Analyzers
```

Add it to the project that holds the Features. It is only there for the compiler: nothing of it ends up in the app.

| Rule | Severity | Reports |
|---|---|---|
| [DISP001](#disp001) | Warning | A Request without a Handler, or with one of the wrong kind |
| [DISP002](#disp002) | Warning | A Request with more than one Handler |
| [DISP003](#disp003) | Warning | A Request without `[Authorize]` or `[AllowAnonymous]` |
| [DISP004](#disp004) | Warning | A Handler, a validator, an authorizer or an event handler that injects `IDispatcher` |
| [DISP005](#disp005) | Suggestion | An event without a handler in this project |

Change the severity of a rule in `.editorconfig`, such as `dotnet_diagnostic.DISP001.severity = error`.

## DISP001

`AddDispatcher` looks for a Handler in the assembly of the Request, and throws when there is none. A Command needs an `ICommandHandler`, a Request that only reads an `IRequestHandler`. A Request in a project of its own, apart from its Handler, is not a mistake when you register that assembly some other way: switch the rule off there.

## DISP002

`AddDispatcher` throws when two classes handle the same Request. Remove one, or make it `abstract`.

## DISP003

Every Request states who may send it, so a forgotten attribute never quietly means "allowed". The rule is silent in a project with an `IAuthorizationProvider` of its own. When that provider is in another project, switch the rule off: `dotnet_diagnostic.DISP003.severity = none`.

## DISP004

The Dispatcher throws when a Handler, a validator or an authorizer sends another Request, and an event handler runs after the Command, outside the pipeline. Share logic through a Query, an entity method or a service.

## DISP005

An event is of use without a handler in this project only when another app gets it, through a message broker.

If Windows blocks unsigned analyzer DLLs (Smart App Control), the compiler skips these rules with warning CS8034. The Dispatcher still checks DISP001, DISP002 and DISP003 when the app starts.
