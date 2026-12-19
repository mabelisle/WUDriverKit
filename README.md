# WUDriverKit

[![CI](https://github.com/mabelisle/WUDriverKit/actions/workflows/ci.yml/badge.svg)](https://github.com/mabelisle/WUDriverKit/actions/workflows/ci.yml)
[![CodeQL](https://github.com/mabelisle/WUDriverKit/actions/workflows/codeql.yml/badge.svg)](https://github.com/mabelisle/WUDriverKit/actions/workflows/codeql.yml)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/mabelisle/WUDriverKit/badge)](https://scorecard.dev/viewer/?uri=github.com/mabelisle/WUDriverKit)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

Build and maintain a driver library for a laptop model, straight from Microsoft, ready to import into an offline SCCM or any other deployment tool.

WUDriverKit scans a reference laptop once, then keeps a folder of verified, signed driver packages for that model up to date from **any online PC**: it asks Windows Update what it publishes for the laptop's hardware IDs, so the laptop itself is not needed again.

The benchmark it is built for: after a laptop has been imaged with the library's drivers, Windows Update offers no further driver.

> WUDriverKit is an independent tool. It is not affiliated with or endorsed by Microsoft. It talks to the same public Windows Update and Microsoft Update Catalog services a Windows PC uses; those services are not documented APIs and can change without notice.

## Why

Driver packs from the vendor lag behind, and searching the Microsoft Update Catalog by hand does not scale: a hardware ID returns hundreds of near-identical entries, capped at 1000 before sorting, with nothing saying which one a given laptop would actually receive.

Windows Update already knows the answer. WUDriverKit lets it do the discovery:

- on the laptop, through the Windows Update Agent (the same COM API Windows uses);
- from any other PC, through the Windows Update delivery service, sending the laptop's saved hardware IDs and computer hardware IDs. This is what makes OEM-targeted drivers appear;
- the Update Catalog is a supplement for drivers published only there, with an editable search string per device;
- drivers that are published nowhere can be copied from the laptop's own driver store.

## What you get

- A desktop app (`WUDriverKit.exe`) and a command-line tool (`WUDriverKit.Cli.exe`) over the same engine, in one self-contained folder: copy it, run it, no installation and no .NET needed on the PC.
- One library folder per laptop model and Windows release. It is plain files (JSON plus driver folders), works from a USB drive or a share, and opens on any PC.
- One row per device, and per extension INF, comparing what is **installed**, what the **library** holds, what **Windows Update** publishes and what the **MS Catalog** lists.
- One folder per driver, named `Class - Provider - Name - Version`, with stable names that never contain update IDs.
- Firmware kept separately under `Firmware`.
- Superseded packages are moved to `History\Superseded`, never deleted, which tells you what to remove from SCCM.
- Optional install of library packages on the laptop (`pnputil`), to prove the library is complete before it goes into a task sequence.

### Every package is verified

A package only enters the library when:

- every file listed in the INF's `SourceDisksFiles` exists (including files inside a CAB named by `SourceDisksNames`, as printer drivers do);
- the package has a catalog, the catalog itself carries a valid signature chaining to a trusted root, and every INF and every referenced file is listed in it, so Windows will not call the driver unsigned;
- every downloaded file matches the digest the service published for it.

"Doubt is an error": an unrecognised MS Catalog page, a truncated result list or a hash mismatch is reported as such, never as "no updates".

"Newer" means driver date first, then version, which is how Windows ranks drivers.

## Requirements

- Windows 10 or 11, x64.
- Nothing else: the published folder carries its own .NET runtime.
- Administrator rights only for two things, both on the reference laptop: downloading through the Windows Update Agent, and installing from the library. Scanning, checking, and downloading from another PC need none.
- Internet access to Windows Update / the Update Catalog from the PC that checks and downloads. The reference laptop can stay offline.

## Download

Get the latest `WUDriverKit-<version>-win-x64.zip` from [Releases](https://github.com/mabelisle/WUDriverKit/releases/latest) and extract it anywhere. It holds `WUDriverKit.exe` (the app), `WUDriverKit.Cli.exe` (the command line) and a `WUDriverKit` folder with everything they need; keep the three together.

To check the download, compare its hash with `SHA256SUMS.txt` from the same release:

```powershell
Get-FileHash .\WUDriverKit-*-win-x64.zip -Algorithm SHA256
```

Each zip also carries a signed build-provenance attestation, proving it was built by this repository's release workflow from the tagged source: `gh attestation verify <zip> --repo mabelisle/WUDriverKit`.

### Windows SmartScreen

The executables are not code-signed, so the first launch may show **Windows protected your PC**. Choose **More info**, then **Run anyway**. If the zip itself is blocked, open its **Properties** and tick **Unblock** before extracting, or run `Unblock-File` on it. Organisations that only allow signed software can build from source (below) and sign with their own certificate.

### Code signing policy

Code signing of the release executables is being set up with free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org). Until a release says it is signed, the SmartScreen note above applies.

- Only builds made by this repository's [release workflow](.github/workflows/release.yml) from a tagged commit are signed; nothing built on a personal machine is.
- Committers and reviewers: [members of this repository](https://github.com/mabelisle/WUDriverKit/graphs/contributors). Approver for each signing request: the owner, [Marc-Andre Belisle](https://github.com/mabelisle).
- Privacy: WUDriverKit does not send information to any networked system except Microsoft's Windows Update and Update Catalog services, and only when the user asks it to check or download drivers (see the note at the top of this page). It has no telemetry.

## Getting started

1. Copy the extracted folder to the reference laptop, run `WUDriverKit.exe` and choose **New library from this PC**. Offline is fine, and better: see the help.
2. On an online PC, open the library, **Check > Windows Update (all devices)**, tick rows, **Download checked from Windows Update**.
3. Optionally **Check > MS Catalog** and download what is newer there.
4. On the laptop, as administrator: **Install checked from library**, review the package list, disk space and restart advisories before confirming, then rescan and see what Windows Update still offers.
5. Import the folders under `Drivers` and `Firmware` into SCCM.

The full guide is in [docs/HELP.md](docs/HELP.md), also available in the app under **Help** (F1).

## Command line

```
WUDriverKit.Cli.exe <verb> [--library <path>]
```

| Verb | Admin | Purpose |
|---|---|---|
| `scan` | no | Devices, installed drivers, and what Windows Update offers this PC |
| `download [--all]` | yes | Save the offered drivers into the library without installing them |
| `collect [--all] [--include-preinstalled]` | no | Copy installed third-party drivers from the driver store |
| `check [--fetch] [--all] [--device <text>] [--verbose]` | no | From any online PC: what Windows Update publishes for the saved hardware IDs, compared with the library; `--fetch` downloads |
| `catalog [--device <text>] [--query <q>] [--fetch]` | no | Search the Update Catalog for the library's devices |
| `import <folder>` | no | Add the drivers found in a folder (an extracted vendor download) that serve the library's devices |
| `report --to <new-file.html>` | no | Save the full assessment from a library without going online or copying packages (File > Export assessment report) |
| `rows` | no | The app's rows as text |
| `tidy` | no | Retire superseded packages |
| `inf <file-or-folder>` | no | What the INF parser reads, missing files, signature check |
| `probe-download` | either | Exercise the Windows Update Agent download path with the smallest offer |

Without arguments the CLI shows a menu. Without `--library` it uses `Library\<Manufacturer-Model-Win11-Release>` under the current folder.

## Building

### Install the .NET 10 SDK on Windows

In PowerShell, run `dotnet --list-sdks`. If `dotnet` is not recognized or you do not have SDK 10.0.405 or a newer stable .NET 10 SDK, install or update the SDK (not just the runtime). The minimum SDK bundles the .NET 10.0.16 security fixes in self-contained builds.

```powershell
winget install --id Microsoft.DotNet.SDK.10 --exact --source winget
```

If the SDK is already installed through WinGet, run `winget upgrade --id Microsoft.DotNet.SDK.10 --exact --source winget`.

If WinGet is unavailable, use the Windows x64 **SDK installer** on the [.NET 10 download page](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). After installing, close and reopen your terminal and run `dotnet --list-sdks` again. If `dotnet` is still not recognized but `C:\Program Files\dotnet\dotnet.exe` exists, try `& "$env:ProgramFiles\dotnet\dotnet.exe" --list-sdks`. If the full path works, check that the `dotnet` directory is on your `PATH`.

### Test, publish, and run

Open PowerShell in the cloned WUDriverKit folder (the one containing `WUDriverKit.slnx`). To test changes on `dev` instead of the default branch, first run:

```powershell
git fetch origin
git switch dev
git pull --ff-only origin dev
```

Check the SDK selected by `global.json`, then build and run the xUnit tests:

```powershell
dotnet --version
dotnet test .\WUDriverKit.slnx -c Release
```

Then publish and launch the desktop app:

```powershell
.\publish.ps1
.\publish\WUDriverKit.exe
```

`publish.ps1` builds both the desktop app and CLI into the same layout as the release ZIP. To copy the build to another PC, keep `publish\WUDriverKit.exe`, `publish\WUDriverKit.Cli.exe`, and the `publish\WUDriverKit\` subfolder together.

If PowerShell policy blocks the script, you can publish the projects directly. This puts both executables inside the runtime folder, without the top-level launchers:

```powershell
dotnet publish .\src\WUDriverKit.App -c Release -o .\publish\WUDriverKit
dotnet publish .\src\WUDriverKit -c Release -o .\publish\WUDriverKit
.\publish\WUDriverKit\WUDriverKit.exe
```

The result is a folder rather than a single exe on purpose: security software scans a new 130 MB single-file exe for 10 to 20 seconds before Windows runs it, with nothing on screen. The folder build starts in about two seconds.

### Troubleshoot NuGet restore errors (NU1100)

If restore cannot resolve both test packages (such as xUnit) and `Microsoft.*.Runtime.win-x64` packs, check the NuGet sources from the repository folder:

```powershell
dotnet nuget list source
```

On a personal build machine that uses the public NuGet feed, add it if missing, or enable it if listed as disabled (use the name shown by `list source`):

```powershell
dotnet nuget add source https://api.nuget.org/v3/index.json --name nuget.org
# Or, if the existing nuget.org source is disabled:
dotnet nuget enable source nuget.org
```

Run `dotnet restore .\WUDriverKit.slnx` again before testing or publishing. If the source is already enabled and restore still fails, run `dotnet restore .\WUDriverKit.slnx --verbosity normal` to see which config files and feeds it uses. On a managed machine, use the approved NuGet feed rather than overriding source policy.

## How it is built

| Project | Role |
|---|---|
| `src/WUDriverKit.Core` | The engine: library store, PnP inventory (CfgMgr32), driver store reader, Windows Update Agent client, Windows Update service client, Update Catalog client, INF parser, catalog verification (WinTrust), package builder, supersedence |
| `src/WUDriverKit.App` | WPF desktop app |
| `src/WUDriverKit` | CLI |
| `tests/WUDriverKit.Tests` | Unit tests; external systems sit behind interfaces, tests never touch the live machine |

Components communicate through the library folder only, which is what lets a library created on the laptop keep working on another PC. Design notes are under [docs/](docs/).

Every run writes a log under `Logs` in the program folder, with full error details, Windows Update policy values, and every offer and payload file. Include it when reporting a problem.

## Status and limits

- Works today: scan, rescan with diff, Windows Update and MS Catalog checks, downloads from both, save from laptop, install from library, supersedence.
- Also built: the SCCM bundle export with an explicit ADD / REMOVE / KEEP list (CLI `export` and `verify`), and remove from library.
- Not built yet: marking accessory packages (a dock's driver) apart from the model's.
- x64 only. Windows 11 is what it is used on; Windows 10 should work.
- It does not script SCCM, and it does not fetch drivers from vendor websites.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Everyone taking part is expected to follow the [Code of Conduct](CODE_OF_CONDUCT.md). Report security problems privately as described in [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE).
