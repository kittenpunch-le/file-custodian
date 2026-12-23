# Changelog

All notable changes to File Custodian are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/); versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added
- **More kinds of storage recognised**: Epic, GOG, Xbox and other games; Go, Java/Android, PHP, Ruby, C/C++, Flutter and Godot projects; photo, video, music and document collections; emulator games, disk images, installers and archives; WSL/Docker disks, phone backups, package caches, developer tools and per-program data. Installed programs and games show their real names, and the summary panel shows what each type was detected from.
- **Program Files in smart mode**: programs there are now listed, for uninstalling only.
- **Protected items**: one check now guards every delete in the app. Windows and boot files, Program Files, ProgramData, installed programs and games, other users' files, personal folders themselves and stored keys can't be moved to the Recycle Bin, and the confirmation says why. Virtual machines, phone backups, Git repositories, program data and personal collections come with a warning.
- **Undo a cleanup**: every item moved to the Recycle Bin is now recorded. History → Cleanups lists each cleanup, shows which items are still in the bin, and puts them back where they were. A restore never overwrites a file that has since taken the same place.
- **Always ignore**: right-click an item to leave it out of the lists and the cleanup recommendations for good. Ignored items are managed in the new ⚙ Settings window.
- **Free space over time**: History → Free space charts each drive and estimates when it will be full at the current rate.
- **Duplicate review** (Duplicates button): shows identical files side by side with previews, and can keep the oldest, the newest or the copy in a chosen folder. At least one copy is always kept, and copies are compared again just before anything is moved.
- **Delete, ignore and uninstall from Search and Visualize**: both windows were read-only. Search results can be multi-selected; treemap tiles are selected with Ctrl+click.
- **Uninstall…**: starts the program's own uninstaller (or Steam's) for applications and games.
- **Scheduled scan and low-space warning** (off by default): Windows Task Scheduler runs a daily or weekly scan that adds to the history and warns when a drive is low or will be full within two weeks. It never deletes anything.
- **Export to CSV or JSON** from the main list, search results and history.
- **Saved searches** in Advanced search.
- **Tests**: `dotnet test tests/FileCustodian.Tests`.

### Changed
- **Smart scan rewritten**: it weighs several clues instead of taking the first match, and keeps a program or project together while splitting folders that merely hold several things. The first history comparison after updating will show some items as new or gone because of this.
- **Honest recovered space**: moving files to the Recycle Bin doesn't free any space until the bin is emptied. The app now shows what was actually freed separately from what is still in the bin.
- **Faster Search and Visualize**: the index is kept on disk for up to 7 days, with its age shown and a Re-scan button.
- The main toolbar wraps, so the type filter and search box are visible at the default window size.

### Fixed
- **Smart scan left out large amounts of data**: once a folder contained one recognised item, everything else in it was ignored. It is now listed, either by itself or as "Other files in this folder".
- **Smart scan mislabelled folders**: Unity projects as Visual Studio projects, .NET web apps as JavaScript projects, programs that ship a `requirements.txt` as Python projects, and video folders holding one model file as AI collections.
- **Online-only OneDrive files** no longer count as used disk space in smart scan.
- **Cleanup recommendations suggested files that programs need**: any folder named `bin`, `obj`, `target` or similar counted as build output, including those of installed programs. A folder now needs evidence, such as a project file beside it. Temporary files must be at least 48 hours old to be recommended.
- **Cleanup estimates in smart scan** counted parts of installed applications as removable.
- **Visualize**: double-clicking a treemap tile did nothing, and the folder tree could not be expanded.
- **History**: the "compared with" label was hidden behind its drop-down.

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