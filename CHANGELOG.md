# Changelog

All notable changes to this project will be documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

---

## [1.4.12] — 2026-12-13

### Fixed
- Packages installed for the current user only (e.g. Deno, FFmpeg for yt-dlp) failed to upgrade because winget refuses them from an Administrator process; they are now retried automatically without administrator rights
- Stale "updates" for registry-only entries with an unreadable version, such as `Python 3.14.11` offered `3.14.10`, are no longer listed
- A failing package now logs a hint explaining why when winget reports it is no longer installed

---

## [1.4.11] — 2026-11-15

### Fixed
- Release notes in the *Update Available* and *What's new* dialogs showed raw markdown (`###`, `-`); headings now show as plain text and list items as bullets
- The *Update Available* header was cut off; the "restarts automatically" note now appears at the top of the notes instead

---

## [1.4.10] — 2026-11-15

### Added
- **What's new after updating** — the first time the app opens after updating itself, it shows the release notes for the new version. Fresh installs don't show it, and when the app starts hidden in the tray it waits until you open the window

---

## [1.4.9] — 2026-11-15

### Added
- **CapCut cleanup** — after CapCut is upgraded, the old version folders it leaves in `%LOCALAPPDATA%\CapCut\Apps` (about 1 GB each) are removed automatically. The installed and newest versions are always kept, and nothing is deleted while CapCut is running or when the installed version can't be confirmed

---

## [1.4.8] — 2026-11-12

### Fixed
- **Visual C++ Redistributable AIO** kept showing as *Not installed / Install Available* after a successful install. The AIO only installs the individual Microsoft runtimes and leaves nothing winget can detect, so the app now remembers the version it installed and only offers a newer AIO release

---

## [1.4.7] — 2026-11-12

### Added
- **Cancel button** — while upgrading/uninstalling, the action button becomes *⏹ Cancel* and stops winget together with the installer it launched
- **Visual C++ Redistributable AIO** — offered as *Install Available* when it isn't installed
- **"Still running…" log line** every 2 minutes for installers that work silently (e.g. Visual Studio)
- Store/MSIX apps that need a restart to finish (e.g. Windows Terminal) show *↻ Close app to finish*; the background shell-extension host holding the old version is stopped and the upgrade retried automatically

### Fixed
- App froze during large installs (Visual Studio) when the installer kept winget's output pipe open
- Switching tabs stopped the running scan and discarded its results
- After switching tabs mid-upgrade, the Upgrade button lit up while the checkboxes were locked; the list could not be scrolled during an operation
- Closing the window during an upgrade could show a fatal error
- A missing winget or failed winget source was reported as "All packages are up to date"
- Scans could hang forever (now time out); localized winget output and truncated ids/names are parsed correctly
- Tray *Check for Updates Now*, *Reset Winget Cache* and *Check for App Updates* could run alongside an upgrade
- Self-update did not apply while running in the system tray
- *What's new → Open link* and *Clear Log History* could crash the app
- PATH repair no longer flattens `%VARIABLES%` in the user PATH
- Exit confirmation dialog shown in Vietnamese

---

## [1.4.6] — 2026-11-05

### Added
- **Start with Windows** — Settings option that registers a logon Scheduled Task (falls back to a registry Run key if that fails) to launch the app hidden in the system tray, where it checks for updates silently and shows a balloon tip instead of opening the main window

---

## [1.4.5] — 2026-10-28

### Added
- **Settings are remembered** — Silent, Force, Accept agreements and Include beta/pre-release are saved to `%APPDATA%\WingetManager\settings.ini`
- **Pin management** — right-click a package: *Remove version pin*, *Show pinned packages*, *Select version-locked too*
- **Select all failed** — right-click menu item that ticks every ✗ Failed row so they can be retried together
- **PATH repair** — after an upgrade, stale `WinGet\Packages\...` entries in the user PATH are repointed at the new version folder
- **Restart notice** — installers that return 3010 are reported as "restart required" instead of failed

### Fixed
- The app crashed ("Fatal Error") after an upgrade session with failures when no program was associated with the log file; it now falls back to Notepad
- A package whose upgrade failed vanished on the next scan; failed upgrades now stay listed until they succeed, are removed, or a newer copy is installed
- Exit code 3010 (success, reboot required) was shown as a failure
- Registry-only packages (`ARP\...`, e.g. Bun) failed with `0x8a150044`; they are now upgraded with `--source winget --include-unknown`
- Hint added when winget refuses to change a user-scope package from the elevated app

---

## [1.4.4] — 2026-09-24

### Fixed
- The app could be opened multiple times; a second launch now shows "already running" and exits

---

## [1.4.3] — 2026-09-24

### Fixed
- The header showed "Installed Packages" on startup while the Dashboard was active; it now reads "Dashboard"

---

## [1.4.2] — 2026-09-24

### Added
- **"What's new" for packages** — right-click a row and choose "What's new" to see the package's release notes (fetched on demand via `winget show`), with an "Open link" button to the release page or homepage. Packages without notes in their manifest say so
- **Release notes in the app-update prompt** — the "Update Available" dialog now shows the release notes of the new Winget Manager version before you confirm

---

## [1.4.1] — 2026-09-24

### Fixed
- Elapsed-time label stayed visible on the Settings and Logs views; it now hides with the progress bar
- Dashboard/Updates showed the Installed list after visiting the Installed tab — update results are now kept separately
- Clicking Check Updates or Refresh from the Installed tab crashed with "Index was out of range"; Check Updates now switches to Dashboard first and Refresh repopulates the correct grid
- Elapsed timer stayed frozen at 00:00 while downloading an app update
- "Errors Report" did nothing when the default browser handler failed under the admin token; it now falls back to `explorer.exe` and logs the link if both fail

---

## [1.4.0] — 2026-09-24

### Added
- **Exclude apps from updates** — right-click any row and choose "Exclude from updates"; the app is dropped from the scan results and skipped by the deep-check, so scans are also slightly faster
- **"Excluded Apps" section in Settings** — view, add (by package Id) and remove excluded apps. The list is saved to `%AppData%\WingetManager\excluded.txt` and persists across restarts

### Changed
- Settings panel is now scrollable to fit the new section

---

## [1.3.0] — 2026-09-11

### Added
- **Automatic retry with `--version` on ambiguous winget Id** — winget's own catalog can list two distinct locally-installed products under the same Id (e.g. "Google Chrome" and "Google Chrome Beta" both as `Google.Chrome.Beta.EXE`), refusing upgrade/uninstall with "Multiple versions of this package are installed" until disambiguated. The app now detects that message and automatically retries once with `--version` pinned to the row's own installed version
- **Split log file by operation** — `update.log` (scans, settings, upgrades) and `uninstaller.log` (uninstall sessions) instead of one generically-named file; Settings has separate "Open Update Log" / "Open Uninstall Log" buttons

### Fixed
- Settings panel: the Maintenance section's last button row could overlap the fixed "Log Output" label below it. Regrouped into 3 paired rows and reduced the panel height to fit within the actual available space

### Changed
- "Errors Report" nav now opens the project's feedback form instead of a placeholder personal link

---

## [1.2.3] — 2026-09-11

### Added
- **"Include beta/pre-release versions" setting** (off by default) — packages on a Beta, Dev, Canary, Nightly, Insider, Alpha, or Preview channel (e.g. Google Chrome Beta) are now excluded from the update scan unless this is turned on

---

## [1.2.2] — 2026-09-11

### Changed
- Startup order reversed: the app now checks for its own update first and waits for that to resolve before scanning for winget package updates. Previously the package scan ran first while the self-update check fired in the background unawaited, so the two could run concurrently — pointless work if the user accepted a self-update (the scan's results were discarded on restart anyway), and a contributing factor in the `FormClosing`/`Application.Exit()` crash fixed in 1.2.1

---

## [1.2.1] — 2026-09-11

### Fixed
- Edge components (`Microsoft Edge`, `Microsoft Edge For Game Bar`, WebView/MSIX variants) could surface as upgradeable via the new deep-check fallback and then fail — they're serviced by Windows Update, not winget. Now filtered out by both Name and Id, not just the exact `Microsoft.Edge` id
- The "Support the developer" donate prompt was shown as a modal dialog inside `FormClosing`, which also fires during the in-app self-update's `Application.Exit()` — closing that dialog mid-teardown could throw. It's no longer shown automatically on close

### Changed
- Donate prompt moved to a manual **"💖 Support the Developer"** button in Settings instead of appearing automatically when the app closes

---

## [1.2.0] — 2026-09-11

### Added
- **Deep-check fallback for missed updates** — winget's bulk `upgrade` scan silently drops a package when it hits an ambiguous name match (e.g. multiple "qBittorrent" listings) or when the app is only known locally via its ARP registry key rather than a real winget Id; those packages are now re-queried individually (by exact Id, or by display name for ARP-only entries) to recover the update
- **Track column** in Available Updates — flags packages whose Id names a fixed version line (e.g. `OpenJS.NodeJS.22`) as "🔒 Version-locked"; these are excluded from "Select All" by default but can still be ticked individually
- **Elapsed-time readout** next to the progress bar during scans, upgrades, and uninstalls
- **"Open Log File" button** in Settings — opens `upgrade.log` on demand instead of only when an upgrade fails

---

## [1.1.0] — 2026-07-07

### Added
- **Microsoft Store app updates** — Check for Updates now also scans `winget upgrade --source msstore`, so Store-sourced apps show up alongside regular winget packages
- Upgrading a Store-sourced package automatically appends `--source msstore` to the upgrade command (works for single-package and multi-select upgrades)
- **In-app self-update** — checks GitHub Releases for a newer version on startup, plus a manual "Check for App Updates" button in Settings; downloads and installs the new version automatically, no manual download required

### Fixed
- Installed Packages grid: the dimmed/read-only styling for "Local Registry" rows could be lost after sorting a column — styling is now recalculated per-row on every paint so it survives sorting

### Changed
- Release builds now produce a single `WingetManager.exe` with no companion `.pdb` or `.exe.config` file

---

## [1.0.0] — 2026-06-10

### Added
- **Available Updates** view — scans winget and lists upgradeable packages in a filterable grid
- **Batch upgrade** — select packages individually or via header checkbox, upgrade with progress tracking and cancellation
- **Installed Packages** view — full inventory of all packages known to winget
- **Live Log** view — real-time winget output streamed to a `RichTextBox`, persisted to `winget_manager.log`
- **Settings** tab:
  - Toggle Silent Mode (`--silent`)
  - Toggle Force Install (`--force`)
  - Toggle Accept Agreements (`--accept-package-agreements --accept-source-agreements`)
  - Reset winget sources (`source reset --force --accept-source-agreements`)
  - Clear log file and UI buffer
- Single-EXE distribution: Guna UI2 and Guna Charts DLLs embedded as managed resources via `AssemblyResolve`
- `app.manifest` — `requireAdministrator` so winget operations never fail due to missing elevation
- Custom icon (`winget_manager.ico`) — multi-resolution (16 / 32 / 48 / 256 px, PNG-in-ICO)
- `CancellationTokenSource` per view-switch to abort in-flight background loads when the user navigates away
- Hardware double-buffering on `DataGridView` via reflection to eliminate flicker during large list renders
- File I/O (`AppendAllText`) offloaded from the UI thread with `Task.Run`
