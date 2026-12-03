# Contributing to WUDriverKit

Thanks for helping. Bug reports, measurements from real hardware and pull requests are all welcome.

Taking part means following the [Code of Conduct](CODE_OF_CONDUCT.md).

## Reporting a problem

Open an issue with the **Bug report** form. The most useful things to attach:

- the log from the run, under `Logs` in the program folder (it records errors, Windows Update policy values and every offer and payload file);
- `library.json` and `devices.json` from the library, if you are comfortable sharing them. They name the computer model and its hardware IDs, and `library.json` holds the scanning PC's computer name: remove it if that matters to you.

Do not attach driver packages or bundles.

Security problems go through the process in [SECURITY.md](SECURITY.md), not a public issue.

## Development setup

You need Windows 10 or 11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/mabelisle/WUDriverKit.git
cd wudriverkit
dotnet build WUDriverKit.slnx
dotnet test
```

[AGENTS.md](AGENTS.md) describes the layout and conventions, and [CLAUDE.md](CLAUDE.md) holds the detailed design notes and the package rules learned from real failures. Read the relevant part before changing driver selection, package verification or supersedence.

## Pull requests

1. Open an issue first for anything larger than a small fix, so the approach can be agreed.
2. Branch from `main`, keep the change focused, and add or update tests for every behaviour change.
3. Make sure `dotnet test` passes. The CI workflow runs the same build and tests on Windows.
4. In the description, say what changed and why, how you tested it, and whether it affects driver selection, downloads, verification or bundle contents. Say plainly which paths you could not exercise (for example, those needing administrator rights or the reference laptop).

Do not commit anything under `Library/`, `Logs/`, `Bundles/` or `publish/`, nor real driver packages.

## Releasing (maintainers)

1. Move the `[Unreleased]` entries in [CHANGELOG.md](CHANGELOG.md) under a new version heading, and set `<Version>` in both `src/WUDriverKit.App` and `src/WUDriverKit` project files to match.
2. Merge that to `main`, then tag it: `git tag v0.3.0 && git push origin v0.3.0`.
3. The **Release** workflow tests, publishes, zips, writes `SHA256SUMS.txt`, attests the build and creates the GitHub Release with that changelog section as its notes. A tag with a hyphen (`v0.3.0-rc.1`) makes a pre-release. Running the workflow by hand from the Actions tab is a dry run: it uploads the zip as a workflow artifact and creates no release.

## Licence

By contributing you agree that your contributions are licensed under the [MIT License](LICENSE).
