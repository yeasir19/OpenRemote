# Privacy Policy — OpenRemote

**Effective Date:** December 25, 2026  
**Project:** [OpenRemote](https://github.com/yeasir19/OpenRemote)

OpenRemote is a free, open-source local network (Wi-Fi / LAN) PC remote-control server and mobile/browser client for Windows 10 and Windows 11. Your privacy is fundamental to how OpenRemote is built: **OpenRemote does not collect, transmit, or sell any telemetry, analytics, or personal data.**

---

## 1. Data Collection

OpenRemote collects **zero** telemetry, usage analytics, advertising identifiers, cloud sync data, or remote crash diagnostics. The application operates completely locally on your PC and local area network (LAN).

---

## 2. Local Data Storage & Security

All configuration, paired device records, logs, and optional TLS certificates remain exclusively on your Windows machine under `%AppData%\OpenRemote\`:

- **Configuration (`%AppData%\OpenRemote\config.json`):** Stores server name, port settings (`9710` / `9711`), TrackPad sensitivity, security mode, PBKDF2-SHA256 PIN/user password hashes, pinned launcher apps, disabled remote packs, and desktop window bounds. Corrupt files are backed up locally as `config.corrupt.<timestamp>.json`.
- **Trusted Device Sessions (`%AppData%\OpenRemote\sessions.json`):** Stores SHA-256 hashes of paired device session tokens (never raw tokens), device labels, usernames, remote LAN IPs, and expiration timestamps (`180` days by default) so paired phones stay connected across restarts. You can revoke any or all devices at any time from the desktop app.
- **Optional Self-Signed TLS Certificate (`tls-cert.pfx`, `tls-cert.key`):** Created locally only when you enable **HTTPS (Self-Signed)**. Private keys never leave your PC.
- **Logs (`%AppData%\OpenRemote\logs\openremote-YYYY-MM-DD.log`):** Stores daily rolling local server/connection diagnostic logs (retained for 90 days) so previous logs survive restarts and can be filtered/downloaded by time window (`12h`, `1d`, `15d`, `30d`, `All`).
- **Windows Auto-Start:** When enabled, registers an elevated logon task named `OpenRemote` in Windows Task Scheduler (`HIGHEST` privilege level) so the app launches minimized in the System Tray.

---

## 3. Network Communication

- **Local Network Server (TCP `9710`):** Serves the mobile/browser remote client (`/client`), WebSocket input channel, and MJPEG live screen stream over HTTP (or self-signed HTTPS when enabled). Traffic stays strictly within your local network (Wi-Fi / LAN) unless you manually expose ports on your router.
- **LAN Auto-Discovery (UDP `9711`):** When enabled, responds to local broadcast discovery probes (`OPENREMOTE_DISCOVER`) with server name, version, HTTP port, local IPs, and whether authentication is required.
- **Wake-on-LAN:** Sends a standard 102-byte UDP magic packet on your local network only when you trigger it.
- **Optional GitHub Update Checks:** OpenRemote queries the public GitHub Releases API (`https://api.github.com/repos/yeasir19/OpenRemote/releases/latest`) on startup and periodically to check whether a newer release is available and verify SHA-256 installer checksums. No personally identifying data is sent in update requests.
- **User-Initiated External Links:** Clicking links on the **About** page (GitHub repository, issue tracker, release notes, or optional Polar.sh sponsorship checkout) opens those third-party sites in your default web browser.
- **Browser Local Storage (Mobile Client):** Your phone/browser stores UI preferences (such as favorite bottom navigation tabs) locally in `localStorage` and caches static client assets offline via a Service Worker.

---

## 4. Data Retention & Removal

- Local configuration files, paired devices, certificates, and logs remain under your control until you revoke/clear or delete `%AppData%\OpenRemote\`.
- During interactive uninstallation, OpenRemote lets you choose whether to keep your saved settings (`%AppData%\OpenRemote\`) for future reinstallation or remove them permanently.
- Silent/WinGet uninstalls preserve user settings by default so upgrades and reinstalls remain seamless.

---

## 5. Contact

If you have questions about OpenRemote's privacy or security practices, please open an issue at:  
https://github.com/yeasir19/OpenRemote/issues
