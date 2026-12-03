# Repository Guidelines

Guidance for coding agents and contributors. `CLAUDE.md` holds the full design notes and the hard-won package and selection rules; read it, and the specs under `docs/superpowers/specs/`, before structural work.

## Project structure

WUDriverKit is a C# / .NET 10 Windows tool (`net10.0-windows`, `win-x64`) that builds and maintains a per-laptop-model driver library for offline SCCM. Solution: `WUDriverKit.slnx`.

| Project | Role |
|---|---|
| `src/WUDriverKit.Core` | The engine (class library, root namespace `WUDriverKit`, no console I/O) |
| `src/WUDriverKit.App` | WPF desktop app, published as `WUDriverKit.exe` |
| `src/WUDriverKit` | CLI, published as `WUDriverKit.Cli.exe`: a thin verb layer over Core |
| `tests/WUDriverKit.Tests` | xUnit tests; saved Catalog and Windows Update responses under `Fixtures/` |

Core is split by concern: `Library/` (models, `LibraryStore` — the only reader/writer of a library folder), `Platform/` (PnP inventory, driver store, machine info), `WindowsUpdate/` (WUA COM client, `Fe3Client` for the delivery service), `Catalog/` (Update Catalog client and checks), `Packages/` (INF parser, package builder, catalog signature check, supersedence), `Capture/` (scan, download, collect, check, fetch, install), `Export/` (SCCM bundle). Components talk through the library folder, never directly.

`Library/`, `Logs/`, `Bundles/` and `publish/` hold user data and build output. They are git-ignored; never edit or stage them as part of a code change.

## Build, test and run

Requires the .NET 10 SDK on Windows.

```powershell
dotnet build WUDriverKit.slnx -c Release
dotnet test                                           # all tests
dotnet test --filter "FullyQualifiedName~TidyTests"   # one class
./publish.ps1                                         # the folder users copy and run, under publish/
```

The CLI exercises the engine without the UI; `--all` and a temporary `--library <path>` make it non-interactive:

```powershell
dotnet run --project src/WUDriverKit -- rows --library <path>
dotnet run --project src/WUDriverKit -- check --all --library <path>
```

Some paths need administrator rights or the reference laptop (WUA download, install from library). If you cannot run them, verify the surrounding logic and say plainly what was not exercised.

## Coding style

- Nullable reference types and implicit usings are on. Four-space indentation, file-scoped namespaces, PascalCase public members.
- External systems sit behind interfaces (`IWindowsUpdateClient`, `IPnpInventory`, `IDriverStore`, `IMachineInfo`, `ICabExtractor`). Keep new ones that way so tests never touch the live machine or the network.
- All persisted JSON goes through `LibraryStore` and is written atomically (temp file, then rename).
- `Log` has no console output of its own; front ends set its sinks.
- The app project must not set `InvariantGlobalization` (WPF bindings fail with it).

## Testing

Add or update a test for every behaviour change. Prefer fixtures and fakes over live Catalog, Windows Update or PnP calls. Name tests after the expected outcome. Tests use temporary folders and clean up after themselves.

## Commits and pull requests

Concise imperative subject (`Skip Catalog entries whose details page is gone`), with a body that explains why. Keep commits focused. A pull request summarises the behaviour change, lists the test command and its result, and calls out anything that affects driver selection, downloads, package verification or bundle contents.

## Safety

Downloaded packages and bundles are deployment artifacts. Do not weaken architecture matching, exact hardware-ID matching, hash or signature verification, the "doubt is an error" rule, or firmware separation without explicit review. Superseded and removed packages are moved under `History/`, never deleted.
