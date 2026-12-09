# Glance

Press **Space** on a selected file in File Explorer (or on the desktop) to preview it.
Press **Space** or **Esc** to dismiss. Arrow keys keep working in Explorer and the preview follows the selection.

One 85 KB exe, no dependencies beyond what ships with Windows 10/11.

## Install

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This copies `Glance.exe` to `%LOCALAPPDATA%\Programs\Glance`, adds a per-user startup entry, and starts it.
`uninstall.ps1` reverses all three. The tray icon has **Start with Windows** and **Exit**.

## What it shows

| File | Preview |
| --- | --- |
| Images, video, audio with cover art, anything Explorer can thumbnail | The picture, decoded by Windows straight to window size |
| PDF | Scrollable pages, rendered one at a time as they come into view |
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

## Keys while a preview is open

Explorer keeps keyboard focus the whole time, so its own keys still act on the selected file.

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
| R / Shift+R | Rotate a JPEG, PNG or BMP picture right / left, without losing quality |

You can also drag the preview itself into a mail, a chat or another folder, just as if you were dragging the file.

Rotating a JPEG only changes its orientation tag, as the Photos app does, so rotating it back restores the
original file exactly. PNG and BMP pixels are turned and saved losslessly. The new file is written next to the
original and swapped in only when complete. Read-only and online-only files are left alone, and R typed as part of
a file name (type-to-find) is still just a letter.

## Startup cost

At sign-in Glance installs a keyboard hook and a tray icon, and nothing else; the preview window, the PDF engine
and the shell interfaces are loaded on first use. Measured on the build machine: ready in about 0.2 s using
about 0.1 s of CPU, then about 1 MB of working set while idle.

## When Space is left alone

Space only triggers a preview when the file list itself has keyboard focus. It passes through untouched while
renaming, in the address bar or search box, with Ctrl/Shift/Alt/Win held, when nothing is selected, and when it
follows typed letters within 0.9 s (Explorer's type-to-find, e.g. typing "my file").

## Limits

- File open/save dialogs are not covered, only Explorer windows and the desktop.
- It cannot see key presses while an elevated (administrator) window is in front.
- No video playback or animated GIFs: you get a still frame.
- PDF and text previews are read-only views with no text selection or zoom.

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
| `Loader.cs` | Background loading: file facts, kind detection, text reading, folder totals and peeks, zip index |
| `Pdf.cs` | PDF session and view (Windows.Data.Pdf) |
| `Views.cs` | Info card, image and text views |
| `PreviewForm.cs` | The non-activating preview window, its keys, copy and drag-out |
| `Rotate.cs` | Lossless quarter-turn rotation (Windows.Graphics.Imaging) |
| `Trust.cs` | Authenticode signature check (embedded and catalog) and Mark of the Web |
| `Program.cs` | Entry point, tray icon, startup toggle |

## Diagnostics

- `Glance.exe --snapshot <file> <out.png> [--dark|--light]` renders a preview to a PNG without showing a window.
- `Glance.exe --probe <out.txt>` reports what Glance sees in the foreground window: focus state and selected file.
- `Glance.exe --diag <out.txt>` lists every Explorer window and tab with its selection.
- `Glance.exe --ztest <file> <out.txt>` checks that the preview comes back on top after being pushed behind every other window.
