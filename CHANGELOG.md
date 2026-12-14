# Changelog

All notable changes to File Custodian are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/); versions follow [Semantic Versioning](https://semver.org/).

## [1.1.1a] - 2026-12-13

Bug-sweep release over 1.1.1. No new features.

### Fixed
- **Storage history growth rate**: comparing scans picked backwards in time (older scan as "current") produced meaningless per-day figures; rates now only appear for forward-in-time comparisons.
- **Cleanup recommendations (beta)**: a superseded analysis — after pressing Re-scan mid-run, or after closing the window — could re-enable the grid, hide the progress bar and overwrite the new run's status messages; stale runs are now ignored, and closing the window cancels the background walk.
- **Recovered-space totals**: folders whose size was still computing at delete time counted as zero in the "recovered with File Custodian" total; sizes are now measured before anything is moved, so the history total is accurate.

### Chores
- Removed a stray `*_wpftmp.csproj` build artifact from the repository and added the pattern to `.gitignore`.

## [1.1.1] - 2026-12-13

### Added
- **Intelligent cleanup recommendations** (🧹 button, **beta**): scans for files that are likely unnecessary without ever proposing to remove whole apps or projects — temporary leftovers, browser/shader caches, crash dumps, build artifacts (`bin`/`obj`/`target`), project dependencies (`node_modules`/`.venv`), old installers, obsolete backups, and byte-identical duplicate media/documents. Every recommendation carries an explanation, an estimated recoverable size, a risk level (low → requires review), and the consequence of removing it. Low-risk items are pre-selected; riskier ones wait for manual review. The feature is marked beta and only opens after the user acknowledges that recommendations may be inaccurate and that removing files carries risk. Cleanup goes through the same guarded Recycle-Bin flow, and recovered space is logged to the storage history.
- **Storage history and growth tracking** (📈 button): a lightweight SQLite snapshot (%APPDATA%\FileCustodian\history.db) is saved after every smart scan — one row per logical storage unit plus drive free space. The history window compares any two snapshots: what grew, shrank, appeared or disappeared, with per-folder deltas, a per-day growth rate, net-change summary, and the total space recovered through the app ("how much have I recovered?").

## [1.1.0] - 2026-12-13

### Added
- **App icon**: the folder-and-database shield artwork is now the app icon — embedded in the executable and set on all three windows, so the taskbar, Alt-Tab, and Explorer show it (`530d60c`).
- **Scan progress readout**: a coloured (accent-blue) progress bar with a fixed percentage readout that tracks real overall scan progress — top-level folders across all drives are pre-counted as work units, so the bar shows genuine done/total instead of a fake animation. The bar and percentage sit in fixed-width slots so nothing shifts while folders stream past, and the bar snaps to 100% when results land (`018b8d5`, `c5b856c`, `11b45b4`, `c26fc52`).
- **Remembered column layout**: column widths and order in the grids are saved on exit and restored on next launch (`b392f13`).
- **Smart mode default view**: scanning now defaults to a smart full-disk sweep that surfaces the largest files and logical storage units (games, VMs, etc.) rather than only big loose files (`fe9af40`, `9184542`, `7e083ee`).

### Changed
- **Grid selection UX**: clicking anywhere on a row now selects it, highlights it in blue, and updates the file/folder summary panel — no need to hit the checkbox (`6522e3a`, `b392f13`). The summary header also shows the selected item's name.
- **Type detection**: Steam games registered in the Windows registry are correctly labelled "Steam game" instead of "Application" (`b392f13`).

### Fixed
- **Clipped checkbox**: the checkbox column was 44px wide, too narrow for the themed checkbox, so neighbouring columns cut it off. Widened to 52px in the main grid and the Temp Files grid (`6522e3a`).
- **Click handling**: the rubber-band selection helper used to capture the mouse on every press, interfering with row clicks; it now only captures once a press becomes an actual drag (`6522e3a`).
- **Selection highlight**: clicked rows now get a visible highlight — previously only checkbox-ticked rows were tinted, so a selected row looked unselected (`b392f13`).

## [1.0.0a] - 2026-12-13

### Added
- Initial release of **File Custodian**: a guarded file-tidying app for Windows.
  - Drive overview with space meters, recycle bin inspection, and per-folder sizing.
  - **Space Hogs** scan: finds the biggest folders and logical storage units on watched drives.
  - **Temporary files** sweep with selective cleanup.
  - Smart classification of what's taking up space (games, applications, media, etc.).
  - Modern Fluent UI (dark/light themes via WPF-UI).

### Repository
- `e09be58` Initial commit
- `7577e4a` Add File Custodian, a guarded file-tidying app
- `b9fc798` Mark the build as version 1.0.0a