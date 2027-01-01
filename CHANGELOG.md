# Changelog

All notable changes to **OpenRemote** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.0.3] - 2027-01-01

### Added
- **Live Remote Mouse Cursor Overlay:** Draws the active Windows cursor (`GetCursorInfo` + `GetIconInfo` + `DrawIconEx` with full GDI handle cleanup) inside screen preview and MJPEG live frames.

### Fixed
- **Live Screen `Tap Click` Regression (`v0.0.2`):** Removed a stray `isPcLocked` check inside `bindPanZoom`'s `pointerup` handler in `client.js` that threw a `ReferenceError` on click (`sw.js` → `openremote-client-v23`).
- **Scaled / Mixed-DPI Half-Screen Capture:** Added `PerMonitorV2` DPI awareness in `app.manifest` so `Screen.Bounds`, `CopyFromScreen`, cursor overlay, and `Tap Click` coordinates align in physical pixels without black borders.

## [0.0.2] - 2027-01-01

### Added
- **Desktop `PC Mode` (Pointer Lock) on TrackPad:** Mouse-only `PC Mode` button (hidden on phones/tablets so touch UX stays untouched) enabling unlimited PC-to-PC cursor movement without holding left-click, real Left/Right/Middle click & drag, safe release on `Esc`/blur/tab switch, and `wheel` scroll support.
- **Animated Controls & Window Transitions:**
  - Rectangular rolling **`ON`/`OFF`** power toggle switch with spring settle (`BackEase`).
  - Character-by-character pull-up **`Running` / `Stopped`** status pill with pulsing dot.
  - Smooth directional window/tab switch animations on both the Desktop app and Client WebUI (`sw.js` → `openremote-client-v22`, honors `prefers-reduced-motion`).
- **README Screenshots:** Added Desktop (`Overview`, `Remotes`) and Web Client (`TrackPad`) screenshots in `docs/screenshots/`.

### Changed
- Standardized wording from `"local Wi-Fi"` to **`local network (Wi-Fi / LAN)`** across the app, installer, docs, WinGet manifests, and GitHub repo description.
- Reorganized **About** tab: moved **`What's New`** above `Updates` + `System Overview`, and placed **`Community & Support`** and **`Credits & Licenses`** side-by-side in 2 columns.
- Restored original support labels (`Donate / Support`, `Sponsor-Polar.sh`) while keeping the OpenRemote Polar.sh checkout link.

### Fixed
- Removed duplicate `WoL MAC: Wake-on-LAN MAC:` prefix on the **Overview** card.
- Fixed Settings card reference in `SECURITY.md` (`Security & Access`), stale pre-release wording in `README.md`/`winget/README.md`, and `CONTRIBUTING.md` architecture list (`x64 or x86`).
- Prevented accidental 280ms touch-hold drag when clicking inside the TrackPad with a PC mouse.

## [0.0.1] - 2026-12-26

Initial public release of **OpenRemote** — a free, open-source, zero-cloud local network (Wi-Fi / LAN) Windows PC remote control server and mobile/browser PWA client.

### Added
- **Unified Windows Desktop App (`OpenRemote.exe`):**
  - Modern dark **Indigo-Slate** UI with Sky, Violet, Emerald, Amber, and Rose accents and uniform button sizing (`32px` standard, `28px` compact inline icons).
  - Five full sidebar tabs (`Overview`, `Remotes`, `Settings`, `Logs`, `About`) plus a matching footer **`Exit OpenRemote`** button with an in-app exit confirmation dialog.
  - Brand-new minimalist gradient squircle **`logo.png`** (`512×512`) and multi-resolution **`app.ico`** (`16–256px`).
  - Header controls: live status pill, **`Start`/`Stop`**, **`Reload`**, and primary **`Open Remote`**.
  - **Overview:** Branded Level-H QR pairing card, network address (Wi-Fi / LAN) with copy icon, Firewall setup helper, WoL MAC address with step-by-step tooltip, **`PC Snapshot`** (CPU/RAM progress bars, network speed, uptime), and height-matched scrollable **`Devices`** list with bin-icon per-device revoke.
  - **Compact 2-Column Settings:** `Connection & Startup`, `Security & Access`, `TrackPad & Input`, and `Quick Apps Launcher` with demo placeholders and wrapping `?` tooltips.
  - **Persistent Logs:** Daily rolling files (`openremote-YYYY-MM-DD.log`, 90-day retention) loaded across restarts, **`Level`**, **`Time` (`12h`, `1d`, `15d`, `30d`, `All` default)**, **`Copy`**, **`Download`**, and typewriter-animated search — with filter preferences saved automatically.
  - **Custom Remotes Builder:** Full-width 3-column remote pack grid aligned with the custom `.json` editor, hot-reload, JSON formatting, and inline feedback.
  - **System Tray Integration:** Live running status tooltip and dynamic `Start`/`Stop Server` menu.
  - **GitHub Auto-Updater & Community Links:** Periodic & manual update checks via GitHub Releases, architecture-aware Full/Slim `.NET 10` installer selection, SHA-256 checksum verification, silent upgrade with auto-relaunch (`/SILENT /LAUNCH=1`), skip-version support, and `Community & Support` links (GitHub Repository, Issues, Sponsor).
- **Mobile & Browser PWA Client (`/client`):**
  - Clean centered companion width (`520px` max on desktop) with no broken multi-column squishing.
  - **TrackPad:** 1-finger move/tap/double-tap/tap-and-hold drag; 2-finger scroll/pinch (mode-locked to avoid accidental zoom)/right-click; integrated `Left | • Mid | Right` bar; drag auto-release on blur/disconnect/tab switch; HTTP fallback for taps.
  - **Compact Live Typing Bar:** Typewriter demo text, IME/autocorrect/paste-safe **`Live`** typing diff, **`Send`** (Enter when Live is ON), and **`?`** lower-buttons guide modal.
  - **Smart Modifier & Keyboard Controls:** Tap `Ctrl`/`Shift`/`Alt` once to select, tap again to deselect (never accidentally locks on double-tap), long-press (`450ms`) to hold/lock (`*`). Smart `⊞ Win` key (tap = Start Menu, long-press = hold `Win+` combos). Full ANSI keyboard with **real-time PC Caps Lock indicator**, Numpad, Shortcuts, and an inline **Keyboard Instructions** card.
  - **Live Screen Preview:** Multi-monitor selector (defaults to Primary), MJPEG live stream with automatic cleanup on stop/tab switch, HD/Fast quality, unlimited zoom & pan (pinch/wheel), **`Tap Click`**, **`Save`** (works in Live mode via canvas snapshot), and **`Fullscreen`**.
  - **Media & Now-Playing:** Volume slider with gradient track, playback keys, and active media title detection.
  - **PC Status & Specs:** CPU, RAM, live network speed, storage bars, battery, uptime, motherboard vendor/model, BIOS version, and Running Apps with 2-tap End/Kill.
  - **Apps, URLs & File Browser:** Lazy-loaded searchable Start Menu apps, pinned quick apps, and a **fixed-height scrollable File Browser** with SVG icon actions (`Drives`, `Up`, `Refresh`, `New Folder`, `Copy Path`, `Open`/`Launch`, `Rename`, `Delete`), request ordering guard, and in-app input modals (no native `prompt()`).
  - **Clipboard Sync & Wake-on-LAN:** Two-way clipboard with auto-change banner and plain-HTTP `execCommand` copy fallback, plus WoL MAC helper with clear usage tooltip.
  - **Customizable Bottom Bar & Accessibility:** Pick 1–5 favorite tabs, search clear (`×`) buttons, and clean button focus reset (no stuck post-click highlight).
- **Security & Packaging Foundation:**
  - `PBKDF2-SHA256` auth, 180-day SHA-256-hashed trusted device sessions (`HttpOnly; SameSite=Strict` cookies), IP rate limiting, optional self-signed HTTPS/TLS, and `Private,Domain` Windows Firewall rules.
  - Administrator elevation (`requireAdministrator`) for Task Manager/UIPI input support and elevated Task Scheduler logon startup (`OpenRemote`).
  - Complete GitHub & WinGet foundation: MIT license, `PRIVACY.md`, `SECURITY.md`, `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `THIRD-PARTY-NOTICES.md`, CI/Release workflows, Inno Setup 6 installer script, and validated WinGet manifests.
