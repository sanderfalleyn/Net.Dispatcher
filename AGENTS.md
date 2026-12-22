## Project

Net.Dispatcher: a public NuGet package with a dispatcher for Blazor Server and Web APIs. Start with [README.md](README.md); [CONTRIBUTING.md](CONTRIBUTING.md) has the build, the coding rules, the public API rules and the release steps.

- Build: `dotnet build`. Style rules are build errors.
- Test: `dotnet test`. Uses in-memory SQLite; no database server needed.
- A change to the public API adds a line to `src/Net.Dispatcher/PublicAPI.Unshipped.txt`, or the build fails.
- Never publish to nuget.org yourself: a release is a `v*` tag that a person pushes.
