# File Custodian

An app that lists the items in your Downloads folder and any extra folders you add, identifies each file 
by type, and lets you delete files **only** after you explicitly confirm.

Coded with help from Qwen4-35B-A3B on local hardware. Available under Apache 2.0.

## Modes
- **Smart mode** (default): no folders to add — File Custodian scans every drive and
  shows its **logical storage units**, ranked by size: installed programs, games, projects,
  photo, video and music collections, AI models, virtual machines, phone backups and more.
  - Names come from Windows, Steam, Epic and GOG install records where there are any.
    Otherwise several clues are weighed together, and the summary panel shows which ones.
  - Big files that belong to no unit appear as "Other files in this folder", so large
    amounts of space don't go unmentioned.
  - Program Files is listed for its size, but programs there can only be uninstalled.
    Windows and ProgramData are not scanned.
  - A Cancel button stops a scan at any time, and a progress bar in the status bar shows
    while a search is running.
- **Advanced mode**: the classic behaviour — list the items in your Downloads folder
  and any folders you add, with chips, search, and category filters.
The mode is remembered between runs; switch with the dropdown at the top left.

## Features
- **Lists items** (files and folders) from your Downloads folder on startup (advanced
  mode), or the detected logical storage units across all drives (smart mode).
- **Identifies each item**: type category (Image, Video, Audio, Document, Spreadsheet,
  Presentation, Archive, App/Installer, Code, Font, Other), size, and last-modified date.
- **Add folders**: "＋ Add folder" lets you watch folders on any drive. The list of
  watched folders is remembered between runs (saved in `%APPDATA%\FileCustodian\settings.json`;
  settings from the old "FolderTidy" folder are migrated automatically).
- **Search/filter** by file name, plus a **category dropdown** (Image, Video, …) to show
  just one type of file. Sortable columns — the Size column sorts folders by their
  computed total size.
- **Select all**: a "✓ Select all" button (or Ctrl+A) toggles selection of everything
  currently visible, respecting the active search/category filter.
- **Drag selection**: click and drag across the list to select items with a rubber band,
  Explorer-style. Hold Ctrl while dragging to add to the current selection.
- **Quick multi-select**: Ctrl+click toggles a single item, Shift+click selects everything
  from the last clicked item to the clicked one (ranges follow the active filter).
- **Auto-size columns**: right-click the list → "Auto-size columns" fits every column
  to its contents.
- **Column layout is remembered**: resize or drag-reorder columns and they stay where
  you put them the next time the app opens (saved with your other settings).
- **Keyboard shortcuts**: `Delete` deletes the selected items (same confirmation flow),
  `Ctrl+A` selects all visible, `Enter` opens the selected item, `F5` rescans.
- **Folder sizes**: for each watched folder, File Custodian also computes the total size of
  every subfolder (shown as a second size value and included in the status bar).
- **File summary**: click any row - it highlights with the accent colour and an edge
  pill, and the panel header shows the item's name - and a side panel explains what it
  is in plain
  English — type, size, dates, plus file-specific details (image dimensions, text line
  counts and first line, ZIP contents count, program name/publisher for apps, folder
  contents count). A "Copy summary" button copies the description. All analysis is local;
  nothing is uploaded and no file is modified.
- **Dark mode**: the 🌓/🌙 button switches between light and dark themes (Fluent Mica
  backdrop); the choice is remembered between runs. Default follows your Windows theme.
- **Drive space meters**: a strip in the top toolbar shows every fixed/removable drive's
  fill level — colour-coded bar (green < 75%, amber < 90%, red above), percentage full,
  and used/total capacity. Hover a meter for used/free detail. Refreshes with F5.
- **Space hogs**: the 🔍 button scans your drives for the folders using up the most
  space. Two modes:
  - **Smart folders** (default) lists the same logical units as smart mode, with a
    confidence score. Select one to see why it was recognised, what it consists of, a
    potential cleanup estimate (regenerable parts in amber) and how best to remove it.
  - **All folders** is the traditional recursive size ranking.
  System and critical locations (Windows, ProgramData, Recycle Bin, top-level hidden
  folders, junctions) are never entered or counted (All folders also leaves out Program Files), and root system
  files (pagefile etc.) are excluded. Scans run in the background with progress and a
  Cancel button; double-click a result to open it.
- **Recycle Bin**: the 🗑 button opens the Windows Recycle Bin so you can restore or
  permanently clear items that File Custodian moved there.
- **Temp files**: the 🧹 button opens a Temp Files window listing the items in your user
  temp folder and `C:\Windows\Temp`, with type, size, date, and the same guarded delete
  flow (confirmation screen, Recycle Bin only).
- **Cleanup recommendations** (beta): suggests caches, old temporary files, build output,
  old installers and duplicates, each with a reason and a risk level. Build folders are only
  suggested when a project file next to them shows what they belong to.
- **History**: what grew or shrank between scans, a free-space chart per drive with an
  estimate of when it will be full, and every past cleanup. Items that are still in the
  Recycle Bin can be put back from there.
- **Recovered space**: files in the Recycle Bin still use disk space, so the app shows what
  was actually freed separately from what is waiting in the bin.
- **Visualize**: a treemap, folder tree and file-type breakdown. Double-click a tile to look
  inside it, Ctrl+click to select, right-click for actions.
- **Advanced search**: combine conditions on size, age, type, location and more, save
  searches you use often, and delete or ignore results directly.
- **Duplicates**: compare identical files side by side and choose which copy to keep. At
  least one copy always stays.
- **Always ignore**: right-click an item to leave it out of the lists and recommendations.
  Undo this in ⚙ Settings.
- **Uninstall…**: right-click an application or game to start its own uninstaller.
- **Scheduled scan** (off by default, in ⚙ Settings): a daily or weekly background scan that
  warns you when a drive is running low. It never deletes anything.
- **Export**: save the main list, search results or history as CSV or JSON.
- **Open / Show in Explorer** via double-click or right-click menu.
- **Safe deletion**: nothing is ever deleted automatically. To delete:
  1. Tick the checkboxes next to the items you want removed.
  2. Click **Delete N selected**.
  3. A confirmation screen shows exactly what will be moved and where it came from.
     Items that are **too big for the Recycle Bin** (or on a drive without one) are
     flagged in an amber warning and skipped — they would be deleted permanently,
     which File Custodian never does.
  4. Only if you press **Move to Recycle Bin** does anything happen — a progress bar
     shows each item being moved, and items go to the Recycle Bin, so they can be
     restored.

## Build & run
```powershell
dotnet build -c Release
dotnet run -c Release
```
Executable: `bin\Release\net10.0-windows\FileCustodian.exe`

Run the tests (these also run on Linux and macOS):
```powershell
dotnet test tests/FileCustodian.Tests
```

## Safety notes
- The app never deletes, modifies, or moves files by itself — the only code path that
  removes anything is a confirmed delete, which sends items to the Recycle Bin.
- Some things can't be deleted from any window, whatever is selected: Windows and its boot
  files, Program Files, ProgramData, installed programs and games that have an uninstaller,
  other users' files, your personal folders themselves, and stored keys and passwords.
  The confirmation says why each one is skipped.
- Virtual machines, phone backups, Git repositories, program data and personal collections
  can be deleted, but come with a warning first.
- "Uninstall…" hands over to the program's own uninstaller, which does delete files permanently.
- Restoring a cleanup never overwrites an existing file.
- Items on a drive without a Recycle Bin (some network/USB drives), or too big for it, are
  flagged in the confirmation and skipped.
