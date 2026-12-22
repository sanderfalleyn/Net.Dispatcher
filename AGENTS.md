## Project

Net.Dispatcher: public NuGet packages with a dispatcher for Blazor Server and Web APIs. The core package has no package dependencies; EF Core, Dapper, NHibernate and FluentValidation each have a package of their own. Start with [README.md](README.md); [CONTRIBUTING.md](CONTRIBUTING.md) has the build, the coding rules, the public API rules and the release steps.

- Build: `dotnet build`. Style rules are build errors.
- Test: `dotnet test`. Uses in-memory SQLite; no database server needed.
- A change to the public API adds a line to the `PublicAPI.Unshipped.txt` of that package, or the build fails.
- `src/Net.Dispatcher` gets no package dependencies: a database or validation library goes into a package of its own.
- Never publish to nuget.org yourself: a release is a `v*` tag that a person pushes.
