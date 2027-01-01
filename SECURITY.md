# Security Policy

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `v0.0.x` | Yes |

## Security Architecture

- **Local-First & Zero Cloud:** All control traffic, screen streams, clipboard sync, and file browsing happen directly over your local network (Wi-Fi / LAN).
- **Password & PIN Hashing:** Shared PINs and per-user account passwords are hashed using **PBKDF2-SHA256** (`100,000` iterations, `16`-byte random salt, `32`-byte key).
- **Session Security:** Paired device sessions are persisted only as **SHA-256 hashes** (`sessions.json`), delivered via **`HttpOnly; SameSite=Strict`** cookies (no auth tokens in WebSocket query URLs), and can be revoked individually or all at once from the desktop app.
- **Brute-Force Protection:** Built-in IP rate limiting (`5` failed attempts within `2` minutes triggers a `30`-second lockout) with IPv4-mapped IPv6 normalization.
- **Optional Encrypted Transport:** Enable **HTTPS (Self-Signed)** in Settings to encrypt HTTP/WSS/MJPEG traffic over your local network (Wi-Fi / LAN) using a locally generated 2048-bit RSA self-signed TLS certificate.
- **WebSocket & Launch Safety:** Enforces a `256 KB` WebSocket message size cap, validates URL/app launch schemes, and restricts `/api/system/*` management endpoints to localhost loopback only.
- **Windows Firewall & IPC:** Firewall rules (`OpenRemote TCP` and `OpenRemote Discovery UDP`) are scoped to `Private,Domain` profiles only. Single-instance IPC named pipes use a current-user ACL.
- **Elevation Transparency:** `OpenRemote.exe` requests `requireAdministrator` via `app.manifest` solely so Win32 `SendInput` works on elevated Windows apps (such as Task Manager, Device Manager, and Admin terminals) due to Windows UIPI.

> [!NOTE]
> The default Lock Mode is `No PIN` for instant first-time pairing on a trusted home network (Wi-Fi / LAN). On shared, office, or public networks, enable **Shared PIN** or **Accounts** (and **HTTPS**) in **Settings → Security & Access**.

## Reporting a Vulnerability

**Please do not open a public GitHub issue for security vulnerabilities.**

Instead, report vulnerabilities privately via **GitHub Security Advisories** (`Security` tab → `Report a vulnerability`) on:  
https://github.com/yeasir19/OpenRemote/security/advisories/new

When reporting, please include:
1. OpenRemote version and Windows version (`winver`).
2. Steps to reproduce or proof-of-concept.
3. Potential impact and any suggested mitigation.

We aim to acknowledge reports within 48 hours and provide a fix or mitigation promptly.
