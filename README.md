<p align="center">
  <img src="src/OpenRemote.Server/Assets/logo.png" alt="OpenRemote Logo — Free Local Network (Wi-Fi / LAN) PC Remote Control for Windows 10 and 11" width="96" />
</p>

<h1 align="center">OpenRemote</h1>

<p align="center">
  <strong>Turn your phone or browser into a fast, zero-cloud Windows PC remote control — TrackPad, Keyboard, Live Screen, Media, Files &amp; System Monitor</strong>
</p>

<p align="center">
  <a href="https://github.com/yeasir19/OpenRemote/actions/workflows/ci.yml">
    <img src="https://github.com/yeasir19/OpenRemote/actions/workflows/ci.yml/badge.svg" alt="CI Build &amp; Test" />
  </a>
  <a href="https://github.com/yeasir19/OpenRemote/releases/latest">
    <img src="https://img.shields.io/github/v/release/yeasir19/OpenRemote?color=4F46E5&label=Release" alt="Latest Release" />
  </a>
  <a href="https://github.com/yeasir19/OpenRemote/releases">
    <img src="https://img.shields.io/github/downloads/yeasir19/OpenRemote/total?color=10B981&label=Downloads" alt="Total Downloads" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/License-MIT-38BDF8.svg" alt="MIT License" />
  </a>
  <a href="https://buy.polar.sh/polar_cl_vkP6pbY4of6mlt0KkdBwbD54l95a2UcpZsmp921e52Q">
    <img src="https://img.shields.io/badge/Sponsor-Polar.sh-EC4899.svg" alt="Sponsor OpenRemote" />
  </a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64%20%26%20x86)-6366F1.svg" alt="Windows 10/11 x64 &amp; x86" />
  <img src="https://img.shields.io/badge/.NET-10.0-8B5CF6.svg" alt=".NET 10" />
</p>

---

**OpenRemote** (`v0.0.1`) is a free, open-source `.NET 10` local network (Wi-Fi / LAN) remote-control server for **Windows 10 and Windows 11** with an installable mobile/browser PWA client (`/client`) — **zero paywalls, zero cloud accounts, zero telemetry, and zero external NuGet dependencies**.

---

## Screenshots

<table>
  <tr>
    <th align="center">Desktop — Overview</th>
    <th align="center">Desktop — Remotes</th>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/screenshots/Overview.png" alt="OpenRemote Desktop Overview — QR Pairing, PC Snapshot &amp; Paired Devices" width="100%" />
    </td>
    <td align="center">
      <img src="docs/screenshots/Remotes.png" alt="OpenRemote Desktop Remotes — Built-in &amp; Custom Remote Packs" width="100%" />
    </td>
  </tr>
</table>

<p align="center">
  <strong>Mobile / Browser Client — TrackPad &amp; Shortcuts</strong><br /><br />
  <img src="docs/screenshots/WebClient.png" alt="OpenRemote Web Client — TrackPad, Live Typing &amp; Shortcuts" width="440" />
</p>

---

## Download & Install

Grab the latest Windows installers from **[GitHub Releases](https://github.com/yeasir19/OpenRemote/releases/latest)**:

| Installer | Requirements | Best For |
| :--- | :--- | :--- |
| **`OpenRemote-Setup-x64.exe`** *(Recommended)* | **None** (`.NET 10` bundled + auto Firewall) | 64-bit Windows 10 / 11 PCs |
| **`OpenRemote-Setup-x86.exe`** | **None** (`.NET 10` bundled + auto Firewall) | 32-bit Windows 10 / 11 PCs |

Both installers are **fully self-contained** (zero extra downloads) and **automatically allow Windows Firewall** rules (`TCP 9710` & `UDP 9711`, Private/Domain profiles only).

> **WinGet:** Manifest files are validated and ready in [`winget/`](winget/) for submission to `microsoft/winget-pkgs` as `OpenRemote.OpenRemote`.

Verify download integrity in PowerShell:
```powershell
Get-FileHash .\OpenRemote-Setup-x64.exe -Algorithm SHA256
```

> **Windows SmartScreen / Smart App Control:** Release `v0.0.1` installers are currently **unsigned** while we apply for free open-source code signing through **SignPath Foundation** (see [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md)). Always verify the SHA-256 hash against the matching `.sha256` asset on the [GitHub Releases](https://github.com/yeasir19/OpenRemote/releases/latest) page. On Windows 11 PCs with **Smart App Control** enabled, unsigned apps are blocked until signed; you can also build and run directly from source below.

---

## Key Features (`v0.0.1`)

### Unified Windows Desktop App (`OpenRemote.exe`)
- **Modern Dark Indigo-Slate UI:** Five clean sidebar tabs (`Overview`, `Remotes`, `Settings`, `Logs`, `About`), uniform button sizing, minimalist squircle logo, and a matching footer **`Exit OpenRemote`** button with in-app exit confirmation.
- **QR Code Pairing & Overview:** Pure C# ISO/IEC 18004 Level-H QR generator with centered `OpenRemote` badge, network URL copy icon, Firewall helper, WoL MAC guide tooltip, **`PC Snapshot`** (CPU, RAM, network, uptime), and height-matched scrollable **`Devices`** list with per-device revoke.
- **Header Controls:** Live status pill, animated **`ON`/`OFF`** toggle switch, **`Reload`**, and primary **`Open Remote`**.
- **Compact 2-Column Settings:** `Connection & Startup`, `Security & Access`, `TrackPad & Input`, and `Quick Apps Launcher` with demo placeholders and wrapping `?` tooltips.
- **Persistent Time-Filtered Logs:** Daily rolling logs (`openremote-YYYY-MM-DD.log`, 90-day retention) loaded across restarts, **`Level`**, **`Time` (`12h`, `1d`, `15d`, `30d`, `All`)**, **`Copy`**, **`Download`**, and typewriter-animated search — with saved filter preferences.
- **Custom Remotes Builder:** Full-width 3-column remote pack grid aligned with the `.json` editor, hot-reload, JSON formatting, and inline feedback.
- **System Tray, Auto-Updater & Admin Elevation:** Live status tooltip, dynamic `Start`/`Stop Server` menu, **automatic GitHub Releases updater** (architecture-aware Full/Slim selection + SHA-256 verification + silent upgrade), `requireAdministrator` manifest for Task Manager/UIPI input support, and elevated Task Scheduler logon startup (`OpenRemote`).

### Mobile & Browser Remote Client (`/client`, installable PWA)
- **TrackPad:** 1-finger move, tap, double-tap, tap-and-hold drag (auto-releases on disconnect/blur); 2-finger mode-locked scroll & pinch zoom, right-click; integrated `Left | • Mid | Right` bar; HTTP fallback when WS reconnects.
- **Live Typing Bar & Smart Keyboard:** Typewriter demo text, IME/autocorrect/paste-safe `Live` typing, `?` button guide modal, full ANSI layout with **live PC Caps Lock indicator**, Numpad, Shortcuts, and an inline **Keyboard Instructions** card.
  - **Tap** `Ctrl`/`Shift`/`Alt` once to select, tap again to deselect (no accidental lock on double-tap).
  - **Long-press (`450ms`)** to hold/lock (`*`) until tapped again.
  - **Smart `⊞ Win` key:** tap for Start Menu, long-press to hold `Win+` combos (e.g., `Win+Shift+S`).
- **Live Screen Preview:** Multi-monitor selector (defaults to Primary), **MJPEG live stream** (cleanly disconnects on stop/tab switch), **HD/Fast quality**, **unlimited zoom & pan**, **`Tap Click`**, **`Save`** (works in Live mode too), and **`Fullscreen`**.
- **Media & Now-Playing:** Gradient volume slider, playback controls, and active song/video title detection.
- **PC Status & Running Apps:** CPU, RAM, live network speed, storage bars, battery, uptime, motherboard vendor/model, BIOS version, and Running Apps with 2-tap End/Kill.
- **Apps, URLs & File Browser:** Lazy-loaded searchable Start Menu apps, pinned quick apps, and a **fixed-height scrollable File Browser** with SVG icon actions (`Drives`, `Up`, `Refresh`, `New Folder`, `Copy Path`, `Open`/`Launch`, `Rename`, `Delete`) and in-app input modals.
- **Clipboard Sync, Wake-on-LAN & Custom Bar:** Two-way clipboard with auto-change banner and plain-HTTP copy fallback, WoL helper tooltip, and 1–5 customizable favorite bottom tabs.

### Security & Privacy
- **Local-First & Zero Telemetry:** See [PRIVACY.md](PRIVACY.md).
- **Optional Auth & Encryption:** Open LAN (`No PIN`), `Shared PIN`, or per-user `Accounts` (`PBKDF2-SHA256` + SHA-256 hashed sessions + `HttpOnly; SameSite=Strict` cookies + IP rate limiting), plus optional **self-signed HTTPS/TLS**.
- **Scoped Firewall Rules:** Inbound rules (`OpenRemote TCP` on `9710`, `OpenRemote Discovery UDP` on `9711`) apply to `Private,Domain` profiles only.

---

## Project Structure

```text
OpenRemote/
├── .github/                        # CI, Release, Dependabot, Issue & PR templates
├── docs/
│   └── screenshots/                # README screenshots (Desktop & Web Client)
├── installer/                      # Inno Setup 6 installer script (OpenRemote.iss)
├── scripts/                        # Build-Installer.ps1 (Full & Slim, x64 & x86)
├── winget/                         # WinGet manifests & submission guide
├── src/
│   ├── OpenRemote.Core/            # Config, Interop, IPC, Logging, Network, Remotes, Security
│   └── OpenRemote.Server/          # WPF Desktop App + Kestrel HTTP/HTTPS/WS/MJPEG Server
│       ├── Assets/                 # Minimalist logo.png & multi-res app.ico
│       ├── Desktop/                # MainWindow (Overview, Remotes, Settings, Logs, About)
│       └── Web/                    # Endpoints, WebSocketHandler, WebSecurity, wwwroot/client
├── tests/
│   └── OpenRemote.Tests/           # Standalone unit & HTTP/WebSocket integration test suite
├── Directory.Build.props           # Shared .NET 10 Windows settings & metadata (v0.0.1)
├── OpenRemote.sln
├── CHANGELOG.md
├── CODE_OF_CONDUCT.md
├── CODE_SIGNING_POLICY.md          # Code signing policy (SignPath Foundation)
├── CONTRIBUTING.md
├── LICENSE
├── PRIVACY.md
├── SECURITY.md
└── THIRD-PARTY-NOTICES.md
```

---

## Build & Test from Source

Requires Windows 10/11 and the **[.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)**.

```powershell
# Build solution
dotnet build OpenRemote.sln -c Release

# Run unit & integration tests (standalone console runner)
dotnet run --project tests\OpenRemote.Tests\OpenRemote.Tests.csproj -c Release --no-build

# Run desktop app
dotnet run --project src\OpenRemote.Server\OpenRemote.Server.csproj -c Release
```

### Build Windows Installers (Optional)
Requires [Inno Setup 6](https://jrsoftware.org/isdl.php) (auto-installed via WinGet if missing):

```powershell
.\scripts\Build-Installer.ps1 -Mode Full -Arch All
# Or single architecture:
.\scripts\Build-Installer.ps1 -Mode Full -Arch x64
```

- **Default Ports:** TCP `9710` (HTTP/HTTPS, WebSocket & MJPEG) and UDP `9711` (LAN auto-discovery).

---

## Contributing & License

- Contributions are welcome! Please read [CONTRIBUTING.md](CONTRIBUTING.md) and our [Code of Conduct](CODE_OF_CONDUCT.md).
- To report a security issue, please follow [SECURITY.md](SECURITY.md).
- For release integrity and code signing details, see [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md).
- Licensed under the **[MIT License](LICENSE)** — see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for platform details.
