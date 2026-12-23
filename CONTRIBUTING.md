# Contributing

## Build and test

```shell
dotnet build
dotnet test
```

The tests send Requests through the real Dispatcher, against an in-memory SQLite database per test, with EF Core, Dapper and NHibernate. They need no database server.

The RabbitMQ tests need a RabbitMQ at `RABBITMQ_URI`, and are skipped without one; CI starts one. To run them on your machine:

```shell
docker run -d -p 5672:5672 -e RABBITMQ_DEFAULT_USER=dispatcher -e RABBITMQ_DEFAULT_PASS=dispatcher rabbitmq:4
RABBITMQ_URI=amqp://dispatcher:dispatcher@localhost:5672/ dotnet test
```

The Azure Service Bus tests run against a fake in memory. `AzureServiceBusEmulatorTests` runs against a real namespace, or the emulator, at `SERVICEBUS_CONNECTION_STRING`, and is skipped without it; for the emulator, also set `SERVICEBUS_ADMINISTRATION_CONNECTION_STRING`, with port 5300. CI runs them against the emulator, in a job of its own. To start it yourself, use `.github/service-bus-emulator/docker-compose.yml`: it asks you to accept the licences of the emulator and of SQL Server.

## Layout

```
src/Directory.Build.props                  what every package shares: licence, Source Link, XML docs, public API analyzer
src/Net.Dispatcher/                        the core package, without package dependencies
  Steps/                                   the built-in Pipeline steps
  Events/                                  the outbox delivery, and how events are collected and received
  Forms/                                   DispatcherValidation, for EditForm
  Http/                                    the ProblemDetails exception handler
src/Net.Dispatcher.EntityFrameworkCore/    WithEntityFrameworkCore, and its outbox
src/Net.Dispatcher.Dapper/                 WithDapper and DbSession, and its outbox
src/Net.Dispatcher.NHibernate/             WithNHibernate, and its outbox
src/Net.Dispatcher.FluentValidation/       WithFluentValidation
src/Net.Dispatcher.RabbitMQ/               WithRabbitMq: events through RabbitMQ
src/Net.Dispatcher.AzureServiceBus/        WithAzureServiceBus: events through Azure Service Bus
src/Net.Dispatcher.Testing/                fakes for the tests of an app
src/Net.Dispatcher.Analyzers/              the rules DISP001 and on, for the editor; AnalyzerReleases.*.md lists them
  README.md                                each package's readme on nuget.org; the core's is the README of the repository
  PublicAPI.Shipped.txt                    each package's public API of the released versions
  PublicAPI.Unshipped.txt                  public API changed since the last release
tests/Net.Dispatcher.Tests/                tests of every package, and of the analyzers
build/Net.Dispatcher.CodingRules/          CG0001 and CG0002, the rules .editorconfig cannot express
.github/workflows/ci.yml                   build, test against a RabbitMQ service container, pack; a v* tag publishes every package to nuget.org
.github/scripts/annotate-failed-tests.sh   shows every failed test of a run as an annotation, which needs no sign-in
```

`Net.Dispatcher` stays free of package dependencies: a database, validation or messaging library goes into a package of its own, which plugs into the `DispatcherBuilder` that `AddDispatcher` returns. Every package has the same version.

### Why there is no source generator

`AddDispatcher` finds the Features with reflection. Measured for 0.11, in a cold process on a CI machine, code that a generator would write starts an app 7 ms sooner with 50 Features, 16 ms with 300 and 49 ms with 1000. For that, it could not see private Handlers or the types in Razor files, and would not load where Windows blocks unsigned analyzer DLLs. Native AOT is no reason either while most apps of the Dispatcher cannot use it: Blazor Server does not support it.

## Coding rules

`.editorconfig` holds the rules, and the build breaks on a violation, in Visual Studio, Rider and CI alike:

- file-scoped namespaces; private fields in camelCase without underscore; primary constructors;
- `var` everywhere (IDE0007, plus CG0002 for lambdas and method groups);
- pattern matching instead of casts, `as`, `== null` and `&&`/`||` over one value;
- braces everywhere, except a single `return`, `break`, `continue` or `throw` on the line of its `if`, without an `else` (CG0001);
- public classes and records are `sealed`, unless something derives from them (MA0053);
- nullable reference types, with nullable warnings as errors;
- every public member has an XML comment, which IntelliSense shows in the app.

If Windows blocks unsigned analyzer DLLs (Smart App Control), the compiler skips CG0001, CG0002 and MA0053 with warning CS8034. CI still checks them.

## Public API

`Microsoft.CodeAnalysis.PublicApiAnalyzers` breaks the build when the public API changes without a matching line in `PublicAPI.Unshipped.txt` (RS0016, RS0017). The quick fix in Visual Studio or Rider adds the line. A removed or changed line is a breaking change: it needs a new major version, or a new minor version while the version is 0.x.

## Release

Once, on nuget.org: add a Trusted Publishing policy for this GitHub repository and the workflow file `ci.yml`, for the packages `Net.Dispatcher*`. In the repository's settings, add the secret `NUGET_USER` with the nuget.org user name (not the e-mail address) that owns the policy.

For every release:

1. In every package, move the lines of `PublicAPI.Unshipped.txt` to `PublicAPI.Shipped.txt`, below its first line. A line that starts with `*REMOVED*` instead deletes the line after that prefix from `PublicAPI.Shipped.txt`. Commit.
2. Tag that commit with the version of `VersionPrefix` and push the tag:

   ```shell
   git tag v0.1.0
   git push origin v0.1.0
   ```

The workflow builds and tests the tag, packs every package as that version, and pushes the packages and their symbols to nuget.org. Afterwards, set `VersionPrefix` in `Directory.Build.props` to the next version.
