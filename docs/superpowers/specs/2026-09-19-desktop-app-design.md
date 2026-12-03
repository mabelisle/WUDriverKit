# WUDriverKit desktop app — design

Date: 2026-09-19. Supersedes sections 6 (Catalog tracking) and 9 (Interface) of
`2026-09-18-updatecatalogkit-design.md`; everything else there still applies.

## 1. Why

The CLI reached its limit: each device has three or four versions to show
(installed, in the library, newest on Windows Update, newest on the Catalog),
plus filters and per-device actions. That is a table with a detail pane, not
scrolling text. The engine stays; the desktop app is a new front end on it.

Since the first spec, the laptop-free update check moved from Catalog scraping
to the Windows Update delivery service (fe3, see `WindowsUpdate/Fe3Client.cs`).
The Catalog is now a supplement for drivers published only there (for example
Intel Bluetooth 24.40.10.x), driven by an editable per-device search string.

## 2. Projects

- `src/WUDriverKit.Core` — class library. Everything that exists today
  except `Program.cs` and `Cli/`. No console I/O: progress and log lines go
  through callbacks/`IProgress<T>`; the file log stays in Core.
- `src/WUDriverKit` — the CLI, a thin verb layer over Core. Kept for remote
  diagnostics and for exercising the engine from a shell.
- `src/WUDriverKit.App` — WPF, .NET 10 (`net10.0-windows`), single
  self-contained exe, references Core. MVVM by hand: `MainViewModel`, one
  `DeviceRowViewModel` per row, `INotifyPropertyChanged`, no framework.
- Tests: Core under xUnit as now; new tests for `DeviceViewBuilder`,
  `ScanDiff`, `CatalogQueryStore`, and Catalog page parsing on fixtures. The
  WPF layer is verified by the user running it (the dev PC is not the laptop).

## 3. The row: `DeviceView`

Built in Core by `DeviceViewBuilder` from `devices.json`, the packages, the
last Windows Update check, the last Catalog check and `catalog-queries.json`.
It is the whole contract between engine and UI.

Per device (extensions are separate rows, listed under their device):

- Installed: version, date, INF, provider, the hardware ID it matched; or
  *comes with Windows* when the installed INF is an inbox Microsoft INF.
- In library: package folder, version, date, size, `Source` (Laptop,
  WindowsUpdate, Catalog), saved on.
- Windows Update: newest published version/date/title/size/optional, checked on.
- Catalog: newest matching version/date/title/size, checked on, plus the
  query record (string, `EditedByUser`, `EditedOn`, `LastSearchedOn`, result
  count, matched update ID, last error).
- Status, one of: `NewerOnWindowsUpdate`, `NewerOnCatalog`, `NewerInLibrary`
  (held but not installed on the laptop), `NotInLibrary`, `UpToDate`,
  `ComesWithWindows`, `CheckFailed` (with the reason). "Newer" is date first,
  then version, as everywhere else.

## 4. Library folder additions

- `catalog-queries.json` — one entry per device instance: the query string,
  `EditedByUser`, `EditedOn`, `LastSearchedOn`, `ResultCount`,
  `MatchedUpdateId`, `LastError`. A hand-edited string is never overwritten by
  the tool. Missing entry = the tool guesses from the device name.
- `History/catalog-check-*.json` beside the existing `check-*.json` (renamed
  `wu-check-*.json`) and `scan-*.json`.
- `library.json` gains the reference machine identity: model, serial number,
  BIOS UUID, computer hardware IDs (already present).
- `PackageRecord.Source` gains `Catalog`.

## 5. Main window

As mocked in `.superpowers/brainstorm/*/content/layout-v2.html`.

- Menu: **File** (Open library…, New library from this PC…, Rescan this PC F5,
  Export SCCM bundle…, Exit), **Check** (Windows Update, Catalog, both),
  **Library** (Open folder, Tidy, History), **Help**.
- Title strip: model, Windows release, library path, package count, last scan.
- Filter chips with live counts: All, Newer available, Not in library, In
  library, Comes with Windows, Firmware, Extensions; plus a text search.
- DataGrid: checkbox, Device, Class, Installed, Local library, Saved from,
  Windows Update, Catalog, Status. Sortable columns. A pencil marker on rows
  whose Catalog query was hand-edited.
- Detail pane for the selected row: all four sources in full, the package
  folder, hardware IDs, and the Catalog query string with a *Search now*
  button and the last search outcome ("12 results, 1 matched USB\VID_8087…",
  "edited by you on 2026-09-19" or "guessed from device name").
- Bottom bar for the checked rows, actions named by source: *Save checked
  from laptop*, *Download checked from Windows Update*, *Download checked from
  Catalog*, *Install checked from library*; with count and total size.
- Right-click menu on a row: the same four for that device, *Check Windows
  Update for this device*, *Search Catalog for this device*, *Edit Catalog
  search…*, *Open package folder*, *Copy hardware IDs*. Unavailable items are
  greyed with the reason (nothing newer, same as installed, not this PC, needs
  admin).

## 6. Other screens and states

- **New library**: destination folder picker, then the scan runs, then the main
  window opens on the new library. The default folder name stays
  `<Manufacturer>-<Model>-Win11-<Release>`.
- **Open library**: folder picker; the folder must contain `library.json`.
- **Rescan**: runs the scan against the open library and shows a small "what
  changed" list from `ScanDiff`: devices added, removed, installed version
  changed. The previous scan is kept under `History/`.
- **Running operations**: one at a time. A progress strip at the bottom (stage,
  bar, bytes, cancel) and a collapsible log panel fed by Core's progress
  callbacks. The grid refreshes when the operation finishes. Long work runs
  off the UI thread.
- **Elevation**: WUA download and install from library need admin. When not
  elevated, those actions relaunch the app elevated on the same library path
  (UAC prompt); everything else runs unelevated.
- **Library opened on another PC**: `library.json`'s machine identity is
  compared with this PC. If different, a banner above the grid: *"Library for
  Dell Latitude 3420 (S/N …). This PC is a Dell Precision 5570. Installed
  versions are from the laptop's last scan on 2026-09-19."* The Installed
  column header carries the scan date. Greyed with that reason: Rescan, Save
  from laptop, Install from library, Download via WUA. Available: both checks,
  both downloads (fe3 fetch and Catalog), query editing, export. On the same
  PC the header just shows the scan date.

## 7. New engine pieces

- `InstallService` — `pnputil /add-driver <inf> /install`; exit code 3010 means
  reboot needed and is reported, not hidden; then rescans that device.
- `CatalogClient` — searches `catalog.update.microsoft.com` with a query,
  opens each result's details page, returns title, version, date, class,
  products, size, update ID and the hardware IDs listed there; downloads via
  the Catalog download page. Any unrecognized page, captcha, or truncated
  result set is an error carried on the row (`CheckFailed`), never "up to
  date" ("doubt is an error").
- `CatalogCheckService` — for each device (or one device): query = hand-edited
  string, else a guess from the device name; keep results whose hardware IDs
  include one of the device's IDs; newest by date then version; compare with
  the held package. Records the outcome in `catalog-queries.json`.
- Catalog downloads go through the existing `PackageBuilder` with
  `Source = "Catalog"` and the Catalog update ID as metadata only.
- `ScanDiff` — compares two `ScanResult`s.
- `MachineIdentity` — serial, BIOS UUID, model; stored in `library.json`,
  compared on open.

## 8. Increments

1. Split Core out of the CLI; CLI behaviour unchanged; tests green.
2. WPF shell: open library, grid with Installed / In library / Windows Update
   columns from saved data, chips, detail pane, other-PC banner. No actions.
   First thing the user runs.
3. Actions: New library (scan), Rescan + diff, Save from laptop, Download from
   Windows Update (fe3 fetch anywhere; WUA on the laptop), progress strip,
   log panel, elevation.
4. Catalog: query store, editable string, per-device and all-device search,
   download, `CheckFailed` rows.
5. Install from library.
6. SCCM export bundle (section 7 of the first spec, unchanged).

## 9. Out of scope

Anything cross-platform; a Windows 11 (WinUI) look; SCCM scripting; installing
drivers on a PC other than the one the library was scanned on.
