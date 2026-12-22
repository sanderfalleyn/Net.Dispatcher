# Contributing

## Build and test

```shell
dotnet build
dotnet test
```

The tests send Requests through the real Dispatcher, against an in-memory SQLite database per test. They need no database server.

## Layout

```
src/Net.Dispatcher/                    the package
  Steps/                               the built-in Pipeline steps
  Forms/                               DispatcherValidation, for EditForm
  PublicAPI.Shipped.txt                the public API of the released versions
  PublicAPI.Unshipped.txt              public API added since the last release
tests/Net.Dispatcher.Tests/            pipeline, startup check and analyzer tests
build/Net.Dispatcher.Analyzers/        CG0001 and CG0002, the rules .editorconfig cannot express
.github/workflows/ci.yml               build, test, pack; a v* tag publishes to nuget.org
```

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

Once, on nuget.org: add a Trusted Publishing policy for this GitHub repository and the workflow file `ci.yml`. In the repository's settings, add the secret `NUGET_USER` with the nuget.org user name (not the e-mail address) that owns the policy.

For every release:

1. Move the lines of `PublicAPI.Unshipped.txt` to `PublicAPI.Shipped.txt`, below its first line, and commit.
2. Tag that commit with the version of `VersionPrefix` and push the tag:

   ```shell
   git tag v0.1.0
   git push origin v0.1.0
   ```

The workflow builds and tests the tag, packs it as that version, and pushes the package and its symbols to nuget.org. Afterwards, set `VersionPrefix` in `Directory.Build.props` to the next version.
