# WUDriverKit help

WUDriverKit builds a driver library for one laptop model, so the drivers can be imported into an offline SCCM (or any deployment tool) by hand. It gets the drivers from Microsoft: Windows Update first, the Microsoft Update Catalog as a supplement, and the laptop's own driver store for what is already installed.

The goal: after a laptop has been imaged with the library's drivers, Windows Update has no further driver to offer.

## The idea in one minute

- A **library** is a folder for one laptop model and Windows release, for example `Dell-Latitude-3450-Win11-24H2`. It holds the list of the laptop's devices, and one folder per driver under `Drivers` and `Firmware`.
- You **scan** a reference laptop once. The scan saves its devices and hardware IDs into the library.
- From then on the library works on **any online PC**. WUDriverKit asks Windows Update what it publishes for those hardware IDs, so the laptop itself is no longer needed to check for newer drivers or to download them.
- Every driver is **verified before it is kept**: all the files its INF needs must be present, the package's catalog must carry a valid signature, and every file must be listed in it. A package Windows would call unsigned never enters the library.

## Quick start

1. Copy the `WUDriverKit` folder to the reference laptop (a USB drive works) and start `WUDriverKit.exe` inside it. It needs no installation and nothing else on the laptop.
2. Choose **New library from this PC**, pick the folder where libraries are kept (a USB drive works). A folder named after the model is created and the laptop is scanned. This works without a network; the app then tells you Windows Update was not reached, which is fine.
3. On a PC with internet access (the laptop itself, or another PC after copying the library folder), choose **Check > Windows Update (all devices)**.
4. Tick the rows you want, or tick the box in the column header for all visible rows, then **Download checked from Windows Update**.
5. Optional: **Check > MS Catalog (all vendor-driver devices)**, then **Download checked from MS Catalog** for rows where the MS Catalog has something newer.
6. Back on the laptop, as administrator: **Install checked from library**, restart if asked, then **File > Rescan this PC** (F5). Connect the laptop to the internet and look at Windows Update's optional updates: what it still offers is what the library misses.
7. Import the folders under `Drivers` and `Firmware` into SCCM.

## Should the laptop be online for the first scan?

Offline is better. Once a fresh laptop is online, Windows Update starts installing drivers by itself, so the scan no longer shows the untouched state. Scan offline, do the checks and downloads on another PC, install from the library, and only then connect the laptop to see what Windows Update still wants to add.

## The main window

Each row is one device of the laptop. A device that has **extensions** gets one extra row per extension, shown in grey with "· extension". An extension is a small INF that adds settings on top of the base driver; a device can have several at once, and each is updated separately.

Columns:

- **Installed** - what the laptop was running at its last scan. When the library is open on another PC, the header shows the scan date.
- **Local library** - the version the library holds for this device.
- **Saved from** - where that package came from: Laptop, Windows Update, MS Catalog or Folder (imported).
- **Windows Update** - the newest version Windows Update publishes for this device.
- **MS Catalog** - the newest applicable entry found in the Microsoft Update Catalog. A `?` means the result list was cut off at 1000 entries, so a newer one may exist.
- **Status** - the verdict, explained below.

Bold means "this source has something newer than what the laptop runs". When a date decides rather than the version number, the date is shown beside the version.

The filter chips above the list narrow it down (Needs attention, Newer available, Not in library, ...). The search box looks in names, classes, hardware IDs and folder names. Drag the bar between the list and the details to give the details more room.

### Status values

- **not in library** - a vendor driver exists (installed or published) and the library holds nothing for this device.
- **newer on Windows Update** / **newer on MS Catalog** - that source publishes something newer than the library holds.
- **newer in library** - the library holds a newer version than the laptop runs. Install it from the library.
- **up to date** - the library holds the newest known version.
- **comes with Windows** - the device uses a driver that ships inside Windows. There is nothing to keep.
- **no driver** - the device has a problem code, typically no driver at all.
- **check failed** - the last check ended in an error. The real state is unknown; check again.

### How "newer" is decided

By driver date first, then by version number. This is how Windows itself ranks drivers, and vendors do renumber: a driver going from 10.0.26100.x to 1.0.4.x can still be the newer one.

## Actions

Right-click a row, or tick rows and use the buttons at the bottom.
Click a row checkbox, then hold Shift and click another checkbox to check or uncheck the visible rows between them.

- **Check Windows Update** - asks Microsoft's Windows Update service what it publishes for the device's hardware IDs. Works from any online PC, without administrator rights.
- **Search MS Catalog** checks the device’s hardware and compatible IDs against x64 MS Catalog entries. For automatic searches, the app tries the ID on its own. If one page covers all results and the app has verified a match and accounted for all applicable candidates, it skips release-specific searches for that ID. For larger lists it also checks release-specific results. Different IDs can still reveal a newer driver.
- **Edit MS Catalog search** - the search string is a guess built from the hardware ID and the Windows release. When the guess finds nothing, type your own; a string you typed is never overwritten. Adding the release (for example `24H2`) keeps the result list under the MS Catalog's limit of 1000 entries.
- **Open Microsoft Update Catalog in browser** - opens your search string, the search that found the saved match, or the first guess for the device.
- MS Catalog searches start at least five seconds apart. If Microsoft limits requests, the check waits at least two minutes and then resumes where it was, every time the limit is reached; a search refused again right after its wait gets a longer one, up to fifteen minutes. A request limit never ends the check: press **Stop** (or Esc) during a wait to end it, and the completed results are kept. The check does still stop by itself when the MS Catalog keeps returning empty pages for a search that worked earlier in the run; the status line says so, and the completed results are kept.
- **Stop** (bottom left while something runs, **Check > Stop the running check or download**, or the **Esc** key) - cancels what is running. An MS Catalog search stops at once and keeps the result of every device it had finished; the others stay as they were. Downloads keep what was already saved. A Windows Update check that is stopped saves nothing, because half an answer is not an answer. In `WUDriverKit.Cli.exe catalog`, Ctrl+C does the same: the devices already searched are saved.
- **Download from Windows Update** - downloads the version shown in the Windows Update column into the library. On the laptop itself the download goes through the Windows Update Agent and needs administrator rights (the app offers to restart elevated); anything the agent does not offer, because it is already installed, comes from the online service instead.
- **Download from MS Catalog** - downloads the MS Catalog match into the library.
- **Save installed driver to library** - laptop only. Copies the installed driver from the Windows driver store into the library. Useful for drivers that are published nowhere.
- **Install library version on this PC** - laptop only, administrator. Runs `pnputil /add-driver /install` on every INF of the package, then rereads the devices. "Added to the driver store, but no device switched to it" means Windows considers its current driver at least as good.
- **Open package folder**, **Copy hardware IDs** - what they say.
- **File > Import driver from folder** - for a driver you already have on disk, such as a vendor download that neither Windows Update nor the MS Catalog publishes. Extract it first (the tool reads `.inf` files, not a vendor's `.exe` or `.zip`), then choose the folder that holds the `.inf`, or a folder above several extracted drivers: each folder with an `.inf` becomes one package, with its subfolders. Every driver is verified like a download and refused when it is incomplete, unsigned or cannot install on the library's Windows. A driver for none of the library's devices is skipped. The folder you chose is not changed. Works on any PC.

After every download the library is tidied: a package that another package fully replaces (same INFs, same or newer, same hardware) is moved to `History\Superseded`. Nothing is ever deleted.

## Assessment report

Choose **File > Export assessment report** or run `WUDriverKit.Cli.exe report --library <path> --to <new-file.html>`. Use a new filename in an existing folder. The report includes all saved device and extension rows, regardless of filters or checkboxes. Open it in a browser to read or print it. Review the device names and error messages before sharing it.

The report uses saved scan and check results. It flags problem codes, failed searches and capped MS Catalog results. It does not go online, verify package files or create an SCCM bundle. A missing offer does not prove that a driver is current.

## Review before installing

**Install from library** opens a preview on the reference PC. Check the version changes, package folders and skipped rows. The preview flags less than 2 GiB available on the Windows drive and checks Windows Update and Component Based Servicing for a pending restart. These are advisories, not an estimate of space needed or a guarantee that no restart is pending.

Cancel to leave the PC untouched. If you reopen as administrator, reselect the rows and review again. Only **Install** in the elevated preview starts installation. Every INF in each selected package is processed, so other matching devices can be affected.

## Working on another PC

Copy the whole library folder (or keep it on a USB drive or a share) and open it with **File > Open library**. A yellow banner says the library belongs to another PC. Checks and downloads work as usual; rescan, save from laptop and install are unavailable because they need the laptop.

**Another computer of the same model.** A library is for a computer type, not for one machine. When the PC has the same model as the library but another computer name, the banner says so and offers **Use this PC** (the same as **File > Rescan this PC**). After you confirm, the PC is rescanned: the saved devices and installed versions become this PC's, the library follows this computer name, and save from laptop and install work here. The packages in the library are not touched. Opened again on the first laptop, the library offers the same choice there.

## Importing into SCCM

Each folder under `Drivers` and `Firmware` is one complete, signed driver package, named `Class - Provider - Name - Version`. Import them with the SCCM driver import wizard. Folder names never contain update IDs, so a package keeps its name for as long as it exists. Packages retired by a newer one are under `History\Superseded`, which tells you what to remove from SCCM. A bundle export with an explicit add / remove / keep list is planned.

## When something goes wrong

- **"Windows Update could not be reached (0x8024402C)"** - the PC is offline, or Windows Update is blocked. The scan still saved the devices; check from an online PC.
- **A download is refused: "fails its signature check" or "is incomplete"** - the package as published would not install cleanly. It is not kept. Try the other source (MS Catalog instead of Windows Update, or the reverse), or save the installed driver from the laptop.
- **A row says "skipped"** - the message box gives the reason per row, for example that the row has no Windows Update check yet.
- **An install changes nothing** - Windows ranks drivers itself; a generic or older package is staged but not used. `C:\Windows\INF\setupapi.dev.log` on the laptop has the reason.
- **Anything else** - every run writes a log under `Logs` inside the `WUDriverKit` folder (**Help > Open log folder**), with full error details. Include it when reporting a problem.

## What WUDriverKit does not do

- It does not install or change anything unless you choose **Install**; scanning, checking and downloading only read the PC and write into the library folder.
- It does not script SCCM. Imports stay in your hands.
- It does not fetch drivers from vendor websites. Everything comes from Microsoft's services or from the laptop itself.

## Command line

`WUDriverKit.Cli.exe` offers the same engine for scripts and diagnostics. Run it without arguments for a menu, or with `help` for the verbs: `scan`, `download`, `collect`, `check [--fetch] [--device <text>]`, `catalog`, `rows`, `report --to <new-file.html>`, `tidy`, `inf`, `probe-download`. All verbs accept `--library <path>`.
