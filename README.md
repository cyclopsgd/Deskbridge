# Deskbridge

A modern Windows desktop RDP connection manager built to replace mRemoteNG. Designed for infrastructure teams who manage dozens to hundreds of remote connections daily.

## Features

- **Tabs in the title bar**, like in a browser, so the remote desktop gets the room. Sessions open at the size of the window, reconnect by themselves after a network drop, and are cleaned up properly when closed
- **Connection list** with folders, drag-and-drop, search, and editing of one or many connections at once
- **Logins** kept in Windows Credential Manager, per connection or once for a whole folder
- **Command palette** (Ctrl+Shift+P) with fuzzy search across connections and commands
- **Password or PIN lock**, by hand, after idle minutes, when Windows locks, or on minimise
- **mRemoteNG import** with a preview and a choice for connections you already have
- **JSON and CSV export** without passwords
- **Automatic updates** from GitHub Releases
- **Audit log and diagnostic log** in plain files, without passwords
- **Dark Fluent UI** via WPF-UI

## Using Deskbridge

**First start.** Choose a password or a 6-digit PIN, or continue without one. You can change your mind later in Settings.

**Add a computer.** Press Ctrl+N, or import what you have from mRemoteNG. Only the hostname is required. Under *Credentials* choose where the login comes from:

| Choice | What it means |
|--------|---------------|
| Inherit | Uses the login of the folder the connection is in, or of a folder above it |
| Own | Has its own user name and password |
| Prompt | Asks every time, and saves nothing |

To give a whole folder one login, right-click the folder and choose *Edit*. If a login is missing, Deskbridge asks for it when you connect and offers to remember it.

**Connect.** Double-click a connection in the list, or start typing on the home page (Ctrl+T) and press Enter. The home page also has the computers you used last. Type an address that is not in your list to reach that computer once: Deskbridge asks for the login and saves nothing.

**Change a connection.** Move the mouse over it and click the pencil, or select it and press F2. The three dots next to the pencil have everything else, and so does a right-click. The **+** above the list adds connections and groups, and the button left of the tabs hides the list.

**When a session drops.** After a network problem Deskbridge tries again by itself, with longer and longer waits. After a wrong password, or when the server ended the session, it says why and waits for you.

**A server that can't prove who it is.** New connections ask before connecting to a server without a trusted certificate, which is normal for many servers inside a company network. Turn *Warn when the server can't be verified* off in the connection to stop the question. Connections made with version 1.2.5 or earlier keep connecting without asking until you turn it on; select several and choose *Edit* to change them together.

**Settings** are at the bottom left and open in a tab of their own: text size, locking, limits, import and export, and what happens to your data when you uninstall.

## Where your data is

| What | Where |
|------|-------|
| Connections, settings, logs, audit log | `%AppData%\Deskbridge` |
| Passwords | Windows Credential Manager, under `DESKBRIDGE/` |
| The program | `%LocalAppData%\Deskbridge` |

To back up or move your connections, copy `connections.json` or export them as JSON. Passwords are not in either. Uninstalling keeps your data unless you turned on *Delete my data when uninstalling*.

## Requirements

- Windows 10 version 1809 or later
- .NET 10 runtime (included in self-contained builds)

## Installation

Download `Setup.exe` from the latest [GitHub Release](../../releases) and run it. It installs for the current user only, without administrator rights. The installer is not signed yet, so Windows SmartScreen warns about it: choose *More info*, then *Run anyway*.

**Coming from 1.2.5 or earlier?** Run the new installer over the old version. Don't uninstall the old one first: its uninstaller deletes your connections. Copy the folder `%AppData%\Deskbridge` somewhere to be safe.

Deskbridge looks for a new version when it starts. When there is one, an *Update* button appears in the title bar; click it to download and install.

## Building from Source

```bash
# Clone
git clone https://github.com/cyclopsgd/Deskbridge.git
cd Deskbridge

# Build
dotnet build Deskbridge.sln

# Run
dotnet run --project src/Deskbridge/Deskbridge.csproj

# Test, without the ones that need a real RDP server or take long
dotnet test Deskbridge.sln -- --filter-not-trait "Category=UAT" --filter-not-trait "Category=Slow"
```

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Windows 10+ (WPF dependency)

## Project Structure

```
src/
  Deskbridge/                 # WPF application (UI, ViewModels, dialogs)
  Deskbridge.Core/            # Business logic, interfaces, services, models
  Deskbridge.Protocols.Rdp/   # RDP ActiveX interop (AxMsRdpClient9)
tests/
  Deskbridge.Tests/           # Unit and integration tests
  Deskbridge.UiTests/         # The real window, with fake remote computers
```

## Technology

| Component | Technology |
|-----------|-----------|
| Framework | .NET 10 (C# 14) |
| UI | WPF with [WPF-UI](https://github.com/lepoco/wpfui) Fluent theme |
| MVVM | [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) |
| RDP | AxMsRdpClient9 via classic COM interop |
| Logging | [Serilog](https://serilog.net/) with rolling file sink |
| Auto-update | [Velopack](https://velopack.io/) |
| Credentials | Windows Credential Manager via [AdysTech.CredentialManager](https://github.com/nickvdyck/adystech-credentialmanager) |
| CI/CD | GitHub Actions |

## Keyboard Shortcuts

| Shortcut | Action |
|----------|--------|
| Ctrl+Shift+P | Command palette |
| Ctrl+N | New connection |
| Ctrl+T | Home page, to connect to a computer |
| Ctrl+L | Lock application |
| Ctrl+W / Ctrl+F4 | Close active tab |
| Ctrl+Tab | Next tab |
| Ctrl+Shift+Tab | Previous tab |
| Ctrl+1 to Ctrl+8, Ctrl+9 | That tab, the last tab |
| Ctrl+Shift+T | Reopen the last closed tab |
| F11 | Toggle fullscreen |
| Esc | Exit fullscreen / close palette |

## Security

- Master password or 6-digit PIN protects the UI at rest (PBKDF2-HMAC-SHA256, 600k iterations)
- Credentials stored in Windows Credential Manager (not in config files)
- Idle auto-lock with configurable timeout. Typing in a remote session does not count as activity unless you turn on *Stay unlocked while I work in a session*
- Windows session-lock auto-locks the app
- Audit log of connections, sign-in changes, imports, exports, locks and updates
- No passwords in logs (Serilog redaction policy)
- No credentials in JSON/CSV exports

## Importing from mRemoteNG

1. Click the **+** above the list and choose *Import connections*, or type "import" in the command palette.
2. Select your `confCons.xml`. A file that mRemoteNG encrypted as a whole can't be read; turn full file encryption off there first.
3. Untick what you don't want, and choose what to do with connections you already have (same hostname and port): skip them, replace them, or add another copy.
4. Click *Import*.

Folders, notes, user names, domains and ports come along. Passwords do not: Deskbridge asks for one the first time you connect. Only RDP connections can be opened, so SSH, VNC and other protocols are listed but not imported.

## License

This project is licensed under the GNU General Public License v3.0 -- see [LICENSE](LICENSE) for details.
