# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

> **Note:** this changelog was not maintained between 1.0.0 and 1.2.4 — releases
> v1.0.1 through v1.2.4 (see git tags) are not documented here.

## [Unreleased]

## [1.3.0]

### Update by hand from 1.2.5

The update notice in 1.2.5 and earlier does not work. Download the installer of the new version
once and run it over the old one; your connections and passwords stay.

**Do not uninstall 1.2.5 first.** Its uninstaller deletes all connections and settings. To be safe,
copy the folder `%AppData%\Deskbridge` somewhere before you begin.

### Changed

**A new look**
- Tabs are in the title bar, like in a browser, and the blue bar at the bottom is gone. The remote
  desktop has more room.
- A home page with one box to connect, which finds connections by name and takes any address, and
  the computers you used last. *Quick Connect* (Ctrl+T) goes here.
- The list has more space between rows, a dot for connections that are open, and a pencil and a menu on
  the row under the mouse. Adding and importing are behind the **+** above it.
- The fields below the list are gone. Everything about a connection is in one place, its editor: the
  pencil, F2, or *Edit* in the menu.
- Settings have a page of their own with a line of explanation under each one. The idle time is chosen
  from a list; another time that was set before stays.
- Dialogs, menus and the lock screen match. While the app is locked, the tabs don't show server names.

### Fixed

**Your data**
- A `connections.json` that is damaged, locked by another program or from a newer version is no longer
  loaded as an empty list and then overwritten. It is set aside, a copy is used, and Deskbridge says so.
- A change that can't be saved is taken back on screen too, with a message. Saving tries again for
  a moment when a virus scanner or backup program has the file open.
- Uninstalling no longer deletes your connections and settings, unless you turn that on in Settings.
- Two open copies of Deskbridge overwrote each other. Starting it again now shows the one that is open.

**Lock**
- The lock screen could be replaced by another dialog, and shortcuts, exports and menus worked behind
  it. It now covers and switches off the whole window, and sessions stay hidden until you unlock.
- Turning the lock and its idle time on or off takes effect at once and is saved.
- Wrong guesses have to wait longer each time. A damaged password file no longer turns the lock off.

**Sessions**
- Every tab reconnects on its own. Before, a second drop took over the first, and closing a tab did
  not stop its attempts.
- Deskbridge no longer fights over a session that someone else took over, or repeats a wrong password.
  A session that comes back and drops at once is not tried forever.
- Only the session of the active tab shows. Two password prompts at once no longer lose one.
- Dialogs, including the crash dialog, are no longer hidden behind a session.

**Connections and logins**
- Changes to a user name, domain or password take effect everywhere, also in bulk edit and on folders.
- Pressing Enter in a text field of an editor keeps what you just typed.
- Deleting a folder deletes what is in it, after telling you how much that is. Dragging keeps the order.
- Search shows results inside their folders, and only acts on what you can see.
- The user name of a connection wins over the one stored next to its password.
- User names like `bob@company.com` are saved as typed. They came back as user `bob` in the domain
  `company.com`, which is a different account when that is not the name of a Windows domain.
- A screen size set on a connection is used.
- Passwords from before version 1.1 are copied once, and the ones of the Windows Remote Desktop client stay.

**Import and export**
- Replacing connections by an import no longer gives one account the saved password of another.
- A user name written as `CORP\bob` in mRemoteNG is taken apart into user and domain.
- mRemoteNG import keeps notes and server settings, skips connections you already have, and no longer
  turns SSH or VNC entries into RDP connections.

**The rest**
- *Connect all* no longer asks every time when the session limit warning is off.
- Bulk edit no longer moves connections out of their folders when *Group* is ticked without a choice.
- The update notice appears, updating closes the sessions properly first, and progress shows.
- The audit log records all events the documentation lists.
- Command palette arrow keys and Enter, the tab menu, and shortcuts while a text field has the focus.
- Text no longer cut off at larger text sizes, fields that line up, and tabs that scroll to the active one.

### Added

- Asks for a missing password when you connect, and offers to remember it once it worked. A
  wrong one ends the attempt, and connecting again asks again.
- Asks before connecting to a server that can't prove who it is. On for new connections; existing ones
  keep their setting. Also in bulk edit.
- Connect to a computer once without adding it to the list: type its address on the home page (Ctrl+T).
- *Stay unlocked while I work in a session*, off by default.
- *Continue without a password* on first start.
- Tests that drive the real window, in `tests/Deskbridge.UiTests`.

### For maintainers

- The release build uses the `vpk` version that matches the Velopack package.
- The package licence said MIT; it is GPL-3.0, like the `LICENSE` file.

## [1.2.5] - 2026-07-07

### Fixed

Pre-Phase-24 audit remediation (30 findings; see `.planning/pre-phase24-audit.md` for the
resolution map). Highlights:

- RDP disconnect/dispose ownership restructured — disconnect is owned by the pipeline, `Dispose`
  no longer blocks the dispatcher, and host disposal is deferred out of the mstscax COM event
  frame (fixes potential hangs and use-after-free on connection failure/teardown).
- Bulk edit is now truly all-or-nothing — edits apply to clones and the store rolls back its
  in-memory state on a persist failure, so a failed save leaves nothing changed on disk or in memory.
- Toast notifications and the GDI-limit snackbar now render in a top-level popup above the live
  RDP viewport (previously invisible behind the WindowsFormsHost in the app's dominant state).
- DPI-change handling added for cross-monitor drags; airspace snapshot scopes made reentrant;
  stale host registrations purged on session drop.
- UI consistency pass: selected tree rows keep their accent after hover, dialog gutters and
  section headers standardized on tokens, toasts regain the drop shadow and severity colours,
  ellipsis glyphs normalized.

## [1.0.0] - 2026-04-17

### Added

- Tabbed RDP sessions with proper ActiveX lifecycle management (AxMsRdpClient9 via classic COM interop)
- Connection management with folders, drag-and-drop reordering, and credential inheritance (Inherit/Own/Prompt modes)
- Credential inheritance: connections resolve credentials by walking up the group tree until a match is found
- Group-level credentials stored in Windows Credential Manager under `DESKBRIDGE/GROUP/{guid}` targets
- Connection-specific credentials stored under `DESKBRIDGE/CONN/{connectionId}` targets
- Connection editor dialog with General, Credentials, Display, and Notes tabs
- Group editor with credential assignment and inheritance count display
- Command palette (Ctrl+Shift+P) with fuzzy search across connections and commands
- Quick connect (Ctrl+T) for ad-hoc hostname connections
- Global keyboard shortcuts: Ctrl+N (new connection), Ctrl+W (close tab), Ctrl+Tab/Ctrl+Shift+Tab (cycle tabs), F11 (fullscreen), Ctrl+L (lock), Esc (exit fullscreen/close palette)
- Master password and 6-digit PIN lock with PBKDF2-HMAC-SHA256 (600,000 iterations, 256-bit salt, 256-bit derived key)
- Idle auto-lock with configurable timeout (default 15 minutes)
- Windows session-lock detection (SessionLock, ConsoleDisconnect, RemoteDisconnect triggers)
- Lock overlay that collapses WindowsFormsHost children to prevent RDP pixel leakage through WPF airspace
- Toast notification stack for connection events, imports, and update availability
- Auto-update via Velopack with stable and beta channel support (GitHub Releases)
- Silent update check on startup with status bar badge notification
- mRemoteNG import wizard with tree preview and per-duplicate resolution (metadata only, no password import)
- JSON and CSV export (credentials excluded from all exports)
- Structured logging via Serilog with daily rolling files (10 MB cap, 5 retained files)
- Append-only audit log in JSONL format with monthly rotation (records lock/unlock, connect/disconnect, import/export, credential changes)
- Log redaction policy denylisting Password, Secret, Token, CredentialData, ApiKey, ResolvedPassword, and MasterPassword property names
- Dark Fluent UI via WPF-UI 4.2.0 with Mica backdrop and custom #007ACC accent colour
- VS Code-style layout: 36px icon rail, 240px slide-out panel, single-row tab bar, 22px status bar
- RDP reconnection overlay with exponential backoff (2s, 4s, 8s, max 30s)
- Airspace flicker mitigation: bitmap snapshot swap during window drag/resize (WM_ENTERSIZEMOVE/WM_EXITSIZEMOVE)
- Window state persistence (position, size, maximised, sidebar state) in settings.json
- Global exception handler with crash dialog
- Credential Guard compatibility: DESKBRIDGE/CONN/ target format avoids TERMSRV/ CredSSP delegation conflicts
- One-time migration from legacy TERMSRV/ credential targets to DESKBRIDGE/CONN/ format
- Change password/PIN dialog for updating master password at runtime
- CI/CD pipeline via GitHub Actions (build, test, publish, release with Velopack packaging)

### Security

- Master password hash stored using PBKDF2-HMAC-SHA256 with 600,000 iterations (OWASP 2023 guidance) and 256-bit random salt
- Hash verification uses constant-time comparison (CryptographicOperations.FixedTimeEquals)
- auth.json stores only the versioned hash envelope (`v1.<base64 salt>.<base64 key>`), never plaintext passwords
- Connection passwords managed by Windows Credential Manager (DPAPI-protected by the OS)
- Serilog destructuring policy redacts sensitive property names before values reach any log sink
- No credentials included in JSON or CSV exports
- No telemetry, analytics, or cloud services (only outbound call is HTTPS to GitHub Releases API for update checks)
- Audit log records all security-relevant events (lock/unlock, credential changes, imports)
- Per-connection error isolation prevents one failed RDP session from affecting others
