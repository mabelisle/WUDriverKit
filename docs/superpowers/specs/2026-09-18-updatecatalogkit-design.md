# WUDriverKit — Design

Date: 2026-09-18
Status: Approved design, pending implementation plan
Replaces: the PowerShell `DriverWorkflow.ps1` / `DriverCatalog` tool

## 1. Goal

For a new laptop model, produce and maintain a driver library that can be exported to an offline SCCM:

- Latest available version of every driver, firmware included.
- No redundant drivers.
- No unknown devices.
- A repeatable check for newer versions that works after the reference laptop is gone.

**Success benchmark:** after the tool finishes on a freshly imaged laptop, Windows Update offers no further drivers. The same holds for a second clean unit deployed from the exported bundle.

### Why a rewrite

The previous tool discovered drivers by searching the Microsoft Update Catalog website by hardware ID. Catalog search is fuzzy text matching; Windows Update instead ranks drivers against a device's full hardware-ID and compatible-ID list. In the final test the old tool resolved all unknown devices, yet Windows Update still installed missed drivers, newer versions, and components that only appear after other drivers install. Discovery through Catalog search cannot match Windows Update. The rewrite makes Windows Update itself the discovery engine and restricts the Catalog to tracking known drivers.

## 2. Constraints

- The reference laptop starts from a **clean corporate Windows 11 x64 image** with no OEM drivers.
- The reference laptop **has internet access during capture** but is **not available afterwards**.
- Future update checks run on an internet-connected **prep computer from saved data only**.
- SCCM and production are offline; the deliverable is a folder bundle.
- Must be vendor-neutral (Dell, HP, others). No OEM driver packs.
- Firmware offered by Windows Update is **in scope**: captured, exported, kept in a separate bundle category.
- Unsigned executables may run with full admin rights on both machines.
- Nothing may need installing on the reference laptop.

## 3. Technology

- **C# / .NET 10**, published as a single self-contained `win-x64` executable: `WUDriverKit.exe`.
- **Windows Update Agent (WUA) COM API** for discovery and installation, accessed through late-bound COM (`dynamic`) behind an interface. `COMReference` is avoided because `dotnet build` does not support it. Trimming is disabled.
- `pnputil.exe` for driver-store export; `expand.exe` for CAB extraction.
- xUnit for tests.

## 4. Architecture

One solution, one executable, strict internal boundaries:

| Component | Responsibility | Depends on |
|---|---|---|
| **Cli** | Guided menu when run without arguments; verbs `capture`, `check`, `review`, `export`, `verify`, `settings` for scripting | all below |
| **Library** | Sole reader/writer of the library folder; atomic writes | file system |
| **Capture** | Preflight, convergence loop, reboot-resume, driver-store export | WUA, pnputil, Library |
| **Catalog** | Typed Update Catalog client: search, detail, download dialog, download; throttle, retry, cache | HTTP |
| **Tracking** | Per-driver query generation and verification; newer-version detection | Catalog, Library |
| **Packages** | CAB extraction, INF parsing, `.cat` verification, package identity and naming | file system |
| **Reports** | HTML pages: capture summary, update review, driver index | Library |
| **Export** | SCCM bundle, overlap check, manifest, verify | Library, Packages |

Capture and Catalog never call each other; they communicate only through the library. A library created on the laptop therefore works unchanged on the prep computer.

External systems (WUA, pnputil, HTTP, clock, scheduled tasks) sit behind interfaces so logic is testable with fakes.

### Library folder

One self-describing folder per laptop model. Every command takes the library as its only input; model, manufacturer, Windows release and build are auto-detected at capture and stored. Changing the target release (24H2 → 25H2) is one setting.

```
Latitude3450-Win11-24H2/
  library.json      model, manufacturer, OS release/build, target release, settings
  devices.json      PnP devices: name, instance ID, hardware IDs, compatible IDs, matched ID, package
  drivers.json      one record per package: metadata, update IDs, query, tracking state
  Drivers/<Provider - Class - Name - Version>/   extracted INF package + package.json
  Firmware/<...>/   same layout, firmware class
  History/          capture log, update checks, approvals, Superseded/ packages
  Reports/          HTML output
  Cache/            Catalog response cache
```

### Package identity and naming

- Folder names derive from the package's own INF: `Provider - Class - Name - Version`. Characters Windows forbids are replaced; collisions get a numeric suffix.
- **Update IDs are metadata only** — never used in any folder, file, or display name. The Catalog publishes many update IDs for identical payloads.
- A package is identified by INF name + provider + version + date. Several update IDs may attach to one package as aliases.
- Each package folder holds `package.json`: provider, class, name, version, date, INF files, update IDs, source (capture or Catalog), payload hash and URL when known, and the **applies-to list**: devices on this model using the package, the exact hardware ID each matched, and every hardware ID the INF supports for the target build.

## 5. Capture procedure (reference laptop)

1. **Start offline.** The documented procedure keeps the laptop off the network until the tool is running, because a clean install begins installing drivers on its own once connected.
2. **Preflight.** Verify admin rights. Detect manufacturer, model, Windows release and build; create the library. Record the baseline device list. Switch automatic updating to notify-only and pause automatic driver installation for new devices, saving the original values. Prompt the user to connect the network. Verify WUA reaches Microsoft's public service (explicit server selection, not WSUS) and that no policy blocks driver delivery; if one does, name it and offer to relax it.
3. **Convergence loop.** Search WUA for applicable drivers and firmware. Record each offer: update ID, title, provider, class, model, hardware ID, version, date. Download and install through WUA. Rescan devices. When a reboot is required, persist state, register a run-once scheduled task, reboot, and resume unattended. Stop when WUA offers nothing on two consecutive scans. A cap of 10 rounds ends the loop as *not converged*. A live status line shows round and progress.
4. **Read final state from Windows.** For every device, read from PnP the matched hardware ID, INF, provider, version, and date — the mapping does not depend on the tool having observed the install. Use WUA update history to recover update IDs for anything installed before the tool started, and mark those drivers "installed before capture began".
5. **Export.** `pnputil /export-driver` every third-party driver-store package into `Drivers/` or `Firmware/`, renamed per section 4, with `package.json` written from INF parsing and the PnP mapping.
6. **Finish.** Restore update settings, remove the scheduled task, write the summary report: every device with driver, version, source; firmware listed separately; gaps (unknown devices, packages without a WUA record, failed installs); and a verdict of **converged** or **not converged**.

The user then copies the single library folder to the prep computer.

## 6. Catalog tracking (prep computer)

### Catalog client

Parses Catalog pages into typed objects: search rows (update ID, title, products, classification, last updated, version, size), detail pages (architecture, provider, class, model, version, date, hardware IDs), and the download dialog (URL, SHA-256, file name). Download hosts must be Microsoft's. Parsing rules carry over from the previous tool's `DriverCatalog.Catalog.ps1`.

### Query generation and verification

For each driver record, candidate queries are generated from the matched hardware ID, most specific first, using the rules proven in the previous tool:

- Full ID, then without `&REV_`, then `VEN&DEV` / `VID&PID`.
- GUID IDs: braces removed, `\` replaced by a space.
- `USB4\…VID_x&PID_y` → `PCI\VEN_x&DEV_y`.
- `ACPI\VEN_X&DEV_Y` → `ACPI\XY`.
- `INTELAUDIO\…CTLR_DEV_x` → `PCI\VEN_8086&DEV_x`.

Translations only discover candidates; they never establish applicability.

A query is **verified** when its results contain the package the library already holds, matched by update ID or payload hash. The first verified query is saved in `drivers.json`. Queries are data, not code: roughly a quarter of drivers are expected to need a manually entered search string. In `review` the user types a string, the tool tests it immediately the same way, shows the results, and saves it permanently if it passes. Verified queries are suggested across libraries when another model has the same device.

Tracking states per driver: **verified**, **needs manual query**, **broken**, **untracked** (deliberately not tracked, e.g. never published in the Catalog), **failed** (with reason).

### Update check (`check`)

For each tracked driver:

1. Run the saved query, reading all result pages. **Never trust Catalog ordering**; sort client-side using four-part numeric version comparison with driver date as tiebreaker.
2. **Canary:** the results must still contain the known current package. If not, mark the query **broken** — never report "up to date".
3. If results hit the 1000-row cap or exceed the page limit, the query is too broad: try narrowing with provider, class, or target release, re-verify with the canary, otherwise send to the manual list.
4. Keep candidates that are x64, same provider and class, list a hardware or compatible ID the recorded device has, fit the library's target release, and are newer by version and date.
5. Collapse candidates with identical payload hashes.

The summary reports counts by state (for example `41 up to date · 3 updates available · 2 need attention`). One difficult driver never blocks the rest. Results go to `History/` and an HTML review page showing current → proposed version, why it matched, and a Catalog link, with approve checkboxes.

### Applying approved updates

Download the CAB, verify SHA-256, extract with `expand.exe` (including nested CABs), delete the CAB after verification (URL and hash stay on record). Then verify the package itself:

- **INF parsing (authoritative):** extract supported hardware IDs from the models sections, honouring architecture and OS-build decorations. The INF must list the device's hardware or compatible ID for the target build, or the update is rejected with the reason shown.
- **`.cat` verification:** the signature is valid and Microsoft-rooted, files match their catalog hashes; `HWID` and `OS` attributes are read as a cross-check.

If the extracted package has the same identity as an existing one, only the update ID alias is recorded. Otherwise the new package **replaces** the old in `Drivers/`; the old one moves to `History/Superseded/`. The active set never holds two versions for the same device.

**Stated limit:** tracking finds newer versions of drivers the library already knows. It cannot reproduce Windows Update's ranking — hence manual approval — and cannot discover drivers for devices never recorded.

## 7. SCCM export

`export` builds a bundle from the active set:

```
Bundle-<Model>-<Release>-<yyyy-MM-dd>/
  Drivers/<Provider - Class - Name - Version>/
  Firmware/<...>/
  Drivers.html, Drivers.csv     package ↔ device index with applies-to lists
  manifest.json                 SHA-256 of every file
```

- **Overlap check:** compare parsed INF hardware IDs across packages; flag any two packages targeting the same ID for the target build and state which one the device uses.
- **Change list:** each export records the library state it came from; the next export lists packages changed since the previous bundle.
- `verify <path>` re-hashes a copied bundle against `manifest.json`.

## 8. Error handling

- **Doubt is an error.** Unrecognized Catalog pages, captchas, truncated result sets, and hash mismatches never count as "no updates". The item is marked failed with its reason, the run continues, and the summary states that it was incomplete.
- Transient Catalog failures retry with backoff; concurrency is limited; responses cache for 24 hours with `--refresh` to bypass.
- Capture state persists after every step; a crash, power loss, or reboot resumes at the correct round. A failed driver install is retried once, then reported; the loop continues.
- Library writes are atomic (temp file, then rename).
- Changed system settings and the scheduled task are restored on success and failure; the next launch cleans up after a run that died.

## 9. Interface

- Run with no arguments: numbered menu — capture this laptop, check library for updates, review/approve, export bundle, verify bundle, settings. The tool prompts for whatever it needs and opens HTML reports for review.
- Verbs with sensible defaults for scripting and scheduled checks. The tool locates the library automatically (current folder, then a configured root) and asks only when ambiguous.
- No command requires passing release numbers, build numbers, or intermediate file paths.

## 10. Testing

- **Unit tests (xUnit):** query generation, INF parser against real INF samples with decorated sections, Catalog parsers against saved real pages (search, detail, download dialog, error, captcha), version comparison, package identity and naming, overlap detection, atomic library I/O.
- **Fakes for WUA, pnputil, scheduler, HTTP:** convergence loop (offers shrinking across rounds, new components appearing mid-run), reboot-resume, install failure, round cap, settings restoration; canary, too-broad, and manual-query flows.
- **Acceptance:** on a freshly imaged laptop, run capture, re-enable Windows Update, scan — pass if no drivers are offered. Then deploy the bundle to a second clean unit and repeat; also no unknown devices.
- **Spike first:** a minimal executable run on a clean image proving (a) a WUA driver search against Microsoft's service works, (b) pausing automatic installs does not block the tool's own searches and installs, (c) `pnputil /export-driver` output is usable. These are the riskiest assumptions.

## 11. Repository layout and the old code

```
src/WUDriverKit/          executable project
tests/WUDriverKit.Tests/  xUnit tests and fixtures
legacy/                        previous PowerShell tool, kept as parsing reference
docs/
```

The PowerShell files move to `legacy/` at the start of implementation and are deleted once the rewrite passes acceptance. `Library/` stays git-ignored.

## 12. Out of scope

- A desktop GUI.
- Discovering drivers without a physical reference device.
- OEM driver-pack integration.
- Importing into SCCM automatically; the bundle is imported by hand.
- Architectures other than x64.
