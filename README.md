# Glance

Press **Space** on a selected file in File Explorer (or on the desktop) to preview it.
Press **Space** or **Esc** to dismiss. Arrow keys keep working in Explorer and the preview follows the selection.

One exe of about 160 KB, no dependencies beyond what ships with Windows 10/11.

## Install

Download `Glance.exe` from the latest release and open it. A small window offers **Install**, with
**Start Glance when I sign in** ticked. Installing is per user and needs no administrator rights:

- `Glance.exe` is copied to `%LOCALAPPDATA%\Programs\Glance`
- a **Glance** shortcut is added to the Start menu
- Glance is listed in **Settings › Apps**, where **Uninstall** removes everything again
- if the box is ticked, it starts when you sign in (the tray icon's **Start with Windows** changes this later)

Opening a newer `Glance.exe` the same way offers **Update**: the running copy is closed, replaced and restarted.
Opening Glance while it is already running shows a note from its tray icon.

**Run without installing** (or holding **Shift** while opening it, or `Glance.exe --portable`) runs that copy
as it is and writes nothing except, if you choose it in the tray, the startup entry.

From a clone of this repo, `install.ps1` builds if needed and installs, and `uninstall.ps1` removes it.
For scripts: `Glance.exe --install [--no-startup] [--no-start]` and `Glance.exe --uninstall [--quiet]`.

## What it shows

| File | Preview |
| --- | --- |
| Images, video, audio with cover art, anything Explorer can thumbnail | The picture, decoded by Windows straight to window size |
| PDF | Scrollable pages, rendered one at a time as they come into view |
| Illustrator (`.ai`) | Its artboards, through the PDF that Illustrator saves inside the file |
| SVG (and `.svgz`) | The drawing, rendered by Glance itself on a checkerboard. If it can't be parsed, its source |
| Word (`.docx`, `.docm`, `.dotx`) | The text reflowed for reading: headings, numbered and bulleted lists, quotes, tables |
| Excel (`.xlsx`, `.xlsm`, `.xltx`) | A grid with column letters and row numbers, one tab per sheet; dates, percentages and decimals formatted |
| PowerPoint (`.pptx`, `.ppsx`, `.potx`) | The deck's thumbnail, then each slide's title, bullets and tables |
| HTML | A reader view: title, headings, lists, tables and code. Pages that are all script fall back to their source |
| Google Drive shortcuts (`.gdoc`, `.gsheet`, `.gslides`, ...) | The info card, with the Google account and the document's link |
| Text and source code (and unknown extensions that turn out to be text) | Monospaced, with line numbers |
| Folders | An info card with totals and the 8 most recently changed items inside |
| Zip archives (also .jar, .nupkg, .vsix, .epub, .apk) | An info card with file count, uncompressed size, and what sits at the top level. Only the archive's index is read: nothing is extracted or decompressed |
| Everything else: apps, other archives, drives | An info card: large icon, kind, size, dates, location; drive capacity |
| Programs, drivers, installers | The info card also shows who signed the file and whether it is intact |
| Anything downloaded from the internet | The info card notes the site it came from |

## Why it stays fast

- **The window never waits.** All disk and shell work is on a background thread. Results that arrive after you have moved on are dropped.
- **Big text files:** only the first 512 KB is read, so a 10 GB log opens like a 10 KB one. The footer says how much is shown.
- **Big images and video:** Windows decodes to the size needed and caches it; the full-resolution pixels are never loaded.
- **PDFs:** the file is streamed, not loaded. Only the pages on screen (plus one either side) are rendered, off the UI thread. A damaged or locked PDF falls back to the info card.
- **Slow files:** if a preview takes longer than 200 ms, the info card appears first and is replaced when the preview is ready.
- **Online-only cloud files** (OneDrive etc.) are never read, since that would download them. They get the info card.
- **Folders:** sizes are counted in the background for up to 4 seconds, then reported as "More than…".
- **Office and HTML:** read as a stream and capped (the first 3,000 paragraphs, 5,000 rows per sheet), and laid out
  on the background thread at the window's width, so a 500-page report opens as quickly as a memo.

## What is never run or fetched

SVG, HTML and Office previews are drawn by Glance from the file's text and shapes, with no browser engine and no
Office. Scripts, macros, animations, links, embedded objects, external images, stylesheets and fonts are never run,
opened or downloaded, and XML entity expansion is bounded with external entities refused. A document that will not
parse falls back to its source text, the Windows thumbnail, or the info card.

## Keys while a preview is open

Explorer keeps keyboard focus the whole time, so its own keys still act on the selected file. All of this also
works in Open and Save dialogs.

| Key | What happens |
| --- | --- |
| Space or Esc | Close the preview |
| Arrow keys, Home, End | Move Explorer's selection; the preview follows |
| Enter | Open the file (Explorer does this); the preview closes |
| Ctrl+Enter | Choose which app to open it with |
| Ctrl+C | Copy the file (Explorer does this) |
| Ctrl+Shift+C | Copy the full path, in quotes |
| Ctrl+Alt+C | Copy the text shown in a text preview |
| Delete | Send to the Recycle Bin (Explorer does this); the preview moves on to the next file |
| F2 | Rename (Explorer does this); the preview closes so the name box is visible |
| Alt+R / Alt+Shift+R | Rotate a JPEG, PNG or BMP picture right / left, without losing quality |

You can also drag the preview (the picture or text, or the file name in its title bar) into a mail, a chat or another folder,
just as if you were dragging the file. It always copies, never moves.

Rotating a JPEG only changes its orientation tag, as the Photos app does, so rotating it back restores the
original file exactly. PNG and BMP pixels are turned and saved losslessly. The new file is written next to the
original and swapped in only when complete. Read-only and online-only files are left alone.

**Pin and resize.** The pin button in the title bar keeps the preview open when you switch to another app; it
still follows your selection whenever you are back in Explorer. Drag any edge to resize: Glance remembers that size
for every preview after it. Double-click the title bar to go back to sizing each preview to fit its file.

## Preview from any app

Copy a file (or the path of a file or folder, even in quotes or as a `file:///` link) anywhere, then press
**Ctrl+Alt+Space**. Press it again, or Esc, to close. Only absolute paths are looked up, and network paths are
checked off the UI thread so an offline share cannot freeze anything.

## Settings

Right-click the tray icon and choose **Settings…** (or double-click the icon) to:

- turn off Alt+R rotation, folder and zip peeks, Open and Save dialog support, or the clipboard hotkey
- pick the clipboard hotkey: Ctrl+Alt+Space, Win+Alt+Space or Ctrl+Shift+Space
- set the text size for text and code previews
- list file types that should only ever get the info card (for example, huge `.psd` or `.mkv` files)
- reset a preview size you chose by dragging

Settings are stored in `HKCU\Software\Glance` and removed when Glance is uninstalled.

## Startup cost

At sign-in Glance installs a keyboard hook and a tray icon, and nothing else; the preview window, the PDF engine
and the shell interfaces are loaded on first use. Measured on the build machine: ready in about 0.2 s using
about 0.1 s of CPU, then about 1 MB of working set while idle.

## When Space is left alone

Space only triggers a preview when the file list itself has keyboard focus. It passes through untouched while
renaming, in the address bar or search box, with Ctrl/Shift/Alt/Win held, when nothing is selected, and when it
follows typed letters within 0.9 s (Explorer's type-to-find, e.g. typing "my file").

## Limits

- In Open and Save dialogs, the folder is read from the dialog's address bar. Inside a library or a virtual
  location (This PC, a phone, a zip opened as a folder) Space is left to the dialog.
- It cannot see key presses while an elevated (administrator) window is in front.
- No video playback or animated GIFs: you get a still frame.
- PDF and text previews are read-only views with no text selection or zoom.
- Office previews show content, not page layout: no fonts, colours, images inside documents, charts or speaker notes.
  Older binary formats (`.doc`, `.xls`, `.ppt`) and password-protected files get the Windows thumbnail if Office
  installed one, otherwise the info card.
- SVG filters, masks and patterns are skipped, and clipping edges are not anti-aliased.
- HTML is a reader view, not the page as a browser draws it: no CSS layout, images or web fonts.
- Google Docs, Sheets and Slides live in Google's cloud. Showing their content would need a Google sign-in and
  network access, so the card shows the account and link instead.
- Illustrator files saved with "Create PDF Compatible File" turned off can only be shown by Illustrator.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

`-Version 1.2.3` stamps the version; `-Sign` signs the result (see the comments in `build.ps1`).
Every push is also built on GitHub Actions; tagging `v1.2.3` publishes a release with checksums and a
build-provenance attestation. See [SECURITY.md](SECURITY.md) for what Glance does on your PC and how to check a download.

Uses the C# compiler included with Windows (`csc.exe`, C# 5) and targets .NET Framework 4.8.
Compiling needs `Windows.winmd` from any Windows 10/11 SDK; running does not.

| Source | Role |
| --- | --- |
| `KeyHook.cs` | Low-level keyboard hook on its own thread; decides in microseconds whether Space is ours |
| `ExplorerSelection.cs` | Finds the selected item in the active Explorer tab or on the desktop |
| `DialogSelection.cs` | Finds the selected item in an Open or Save dialog (address bar + UI Automation) |
| `Loader.cs` | Background loading: file facts, kind detection, text reading, folder totals and peeks, zip index |
| `Pdf.cs` | PDF session and view (Windows.Data.Pdf) |
| `Views.cs` | Info card, image and text views |
| `DocViews.cs` | Reflowed document view (Word, PowerPoint, HTML) and spreadsheet grid (Excel) |
| `Readers.cs` | Office (OOXML) and HTML readers, Google Drive shortcuts |
| `Svg.cs` | SVG parser and GDI+ renderer |
| `PreviewForm.cs` | The non-activating preview window, its keys, copy, drag-out, pin and resize |
| `Rotate.cs` | Lossless quarter-turn rotation (Windows.Graphics.Imaging) |
| `Trust.cs` | Authenticode signature check (embedded and catalog) and Mark of the Web |
| `Program.cs` | Entry point, tray icon, startup toggle, clipboard hotkey |
| `Settings.cs`, `SettingsForm.cs` | Stored preferences and the settings window |
| `Setup.cs` | Per-user install, upgrade and uninstall, and the install window |

The app icon is `assets/glance.svg`, with `assets/glance-small.svg` drawn on the 16 px grid for the tray.
Both are embedded in the exe, which renders them for the tray, the install window and `bin/Glance.ico`.

## Diagnostics

- `Glance.exe --snapshot <file> <out.png> [--dark|--light]` renders a preview to a PNG without showing a window.
- `Glance.exe --probe <out.txt>` reports what Glance sees in the foreground window: focus state and selected file.
- `Glance.exe --diag <out.txt>` lists every Explorer window and tab with its selection.
- `Glance.exe --ztest <file> <out.txt>` checks that the preview comes back on top after being pushed behind every other window.
