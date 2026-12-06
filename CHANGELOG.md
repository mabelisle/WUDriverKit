# Changelog

All notable changes to WUDriverKit are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html). Before 1.0, a minor version may change the library or bundle format.

Each release's section becomes its GitHub Release notes, so add it before pushing the tag.

## [Unreleased]

## [0.2.2]

Maintenance release. Windows targeting behavior and library and bundle formats are unchanged.

### Changed

- Simplified Windows client and server version classification without changing the supported build thresholds or fallback labels.
- Added coverage for version boundaries and fallback cases, and disposed HTTP clients created by the fetch tests.
- Added API documentation and enabled automatic Windows test ZIPs for pull requests that change release metadata.

## [0.2.1]

Maintenance release. Driver handling and library and bundle formats are unchanged.

### Added

- Weekly Windows builds and tests, even when there are no new commits.
- CodeQL scanning and OpenSSF Scorecard checks for the repository.

### Changed

- Updated the .NET test dependencies and pinned the GitHub Actions dependencies to specific commits.
- Expanded the Windows build instructions to cover .NET SDK installation, NuGet restore troubleshooting, testing, and publishing.

## [0.2.0] - 2026-12-03

First public release.

### Added

- Desktop app (`WUDriverKit.exe`) and command-line tool (`WUDriverKit.Cli.exe`) over one engine, shipped as a self-contained Windows x64 folder: no installation and no .NET needed.
- New library from a reference laptop: machine, devices, installed drivers and what Windows Update offers; rescan with a diff.
- Check Windows Update from any online PC using the saved hardware IDs and computer hardware IDs, and download what is missing.
- Check the Microsoft Update Catalog per device with an editable search string, and download from it.
- Save drivers from the laptop's own driver store, download through the Windows Update Agent on the laptop, and install from the library with `pnputil`.
- Every package verified before it enters the library: catalog signature, every referenced file present and covered by the catalog, published digests matched, and able to install on the library's Windows.
- Supersedence: older packages moved to `History\Superseded`, never deleted. Remove from library moves a package to `History\Removed`.
- SCCM bundle export with `Drivers.html`, `Drivers.csv`, an ADD / REMOVE / KEEP list against the previous export and a SHA-256 `manifest.json`; `verify` checks a copied bundle.

[Unreleased]: https://github.com/mabelisle/WUDriverKit/compare/v0.2.2...HEAD
[0.2.2]: https://github.com/mabelisle/WUDriverKit/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/mabelisle/WUDriverKit/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/mabelisle/WUDriverKit/releases/tag/v0.2.0
