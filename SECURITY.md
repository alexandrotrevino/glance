# Security

## What Glance does on your PC

Glance runs as you, with no administrator rights. Glance itself makes no network connections (thumbnails come from the
shell handlers installed on your PC, as in Explorer).

- **Keyboard.** It installs a low-level keyboard hook, the standard Windows mechanism for a global shortcut.
  The hook looks at each key only to decide whether it is Space or Esc aimed at a File Explorer file list.
  It does not record, store or send keystrokes. See `src/KeyHook.cs`; the whole decision is about 80 lines.
- **Install.** Installing copies the exe to `%LOCALAPPDATA%\Programs\Glance`, adds a Start menu shortcut and an
  entry under `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Glance` (so it shows in Settings › Apps),
  and removes the "downloaded from the internet" mark from the installed copy only. Uninstalling removes all of it.
- **Startup.** It adds one value, `Glance`, under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
  The tray menu's **Start with Windows**, the install window's checkbox and uninstalling remove it.
- **Files.** Previews only read files. Online-only cloud files are never opened. The **Open** button hands the
  file to Windows exactly as a double-click in Explorer would, including SmartScreen and "downloaded from the
  internet" warnings; for programs and installers the button says **Run**.
- **Signatures.** For programs, drivers and installers the info card shows who signed the file and whether it
  is intact, using the same Authenticode check Windows uses (offline; revocation lists are not fetched).
  Files downloaded from the internet are labelled with the site they came from (host name only).

These are the same patterns some malware uses (a keyboard hook plus a Run key), so an unsigned copy of Glance
can be flagged by antivirus heuristics or SmartScreen. Signed releases avoid most of that; see below.

## Checking a release

Each release on GitHub is built by `.github/workflows/build.yml` on GitHub's own Windows machines, and comes with:

- `SHA256SUMS.txt`: compare with `Get-FileHash .\Glance.exe`.
- A build-provenance attestation that ties the exe to the exact commit and workflow run:

  ```powershell
  gh attestation verify .\Glance.exe --repo alexandrotrevino/glance
  ```

- When signing is set up, an Authenticode signature: `Get-AuthenticodeSignature .\Glance.exe`.

## Reporting a problem

Please report security issues privately through GitHub: **Security → Report a vulnerability** on this repository,
rather than in a public issue.
