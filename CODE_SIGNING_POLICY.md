# Code Signing Policy — OpenRemote

This policy describes how **OpenRemote** builds, reviews, approves, and signs official Windows release artifacts.

> **Status:** Prepared for application to the **SignPath Foundation** open-source code signing program. Once approved, official releases will include Authenticode signatures provided by SignPath:
>
> Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

---

## 1. Project & License

- **Project:** OpenRemote (`https://github.com/yeasir19/OpenRemote`)
- **Releases:** `https://github.com/yeasir19/OpenRemote/releases`
- **License:** [MIT License](LICENSE) (OSI-approved, no commercial dual-licensing)
- **Dependencies:** Zero external NuGet packages and zero bundled third-party JavaScript libraries. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- **Privacy Policy:** [PRIVACY.md](PRIVACY.md) (zero telemetry, local-only operation)
- **Security Policy:** [SECURITY.md](SECURITY.md)

---

## 2. Team Roles & Responsibilities

Only the members listed below may modify code, review pull requests, approve releases, and trigger signing requests:

| Role | GitHub Account | Responsibilities |
| :--- | :--- | :--- |
| **Author / Committer** | [`yeasir19`](https://github.com/yeasir19) | Maintains source code, tests, docs, and release tags |
| **Reviewer** | [`yeasir19`](https://github.com/yeasir19) | Reviews code changes and CI build/test results |
| **Approver** | [`yeasir19`](https://github.com/yeasir19) | Manually approves official release signing requests in SignPath |

Pull requests from external contributors require review and approval before being merged into `main`.

---

## 3. Scope of Signed Artifacts

### Signed with OpenRemote / SignPath Foundation Certificate
The following first-party release binaries produced from tagged `v*` releases on `main` are eligible for signing:

- `OpenRemote-Setup-x64.exe` (Inno Setup 6 installer, x64)
- `OpenRemote-Setup-x86.exe` (Inno Setup 6 installer, x86)
- `OpenRemote.exe` (desktop server launcher)
- `OpenRemote.dll` (desktop app & embedded Kestrel server)
- `OpenRemote.Core.dll` (core config, security, network, and interop library)

### Not Signed with This Certificate
- **Microsoft `.NET 10` runtime & ASP.NET Core/WPF framework binaries** bundled in self-contained installers retain their original **Microsoft Corporation** signatures.
- **No third-party unsigned executables** are bundled in OpenRemote releases.

---

## 4. Build & Signing Pipeline

- All official releases are built exclusively on **GitHub-hosted runners** (`windows-latest`) via [`.github/workflows/release.yml`](.github/workflows/release.yml).
- Every release build runs `dotnet build OpenRemote.sln -c Release` and the automated test suite (`OpenRemote.Tests`) before packaging installers.
- Release signing requests are triggered only from version tags (`v*`) and require manual approval before a certificate signature is applied.
- Each release publishes SHA-256 checksum files (`.sha256`) alongside the installers so users can verify download integrity.

---

## 5. File Metadata Guarantees

Official signed binaries match OpenRemote's project metadata defined in [`Directory.Build.props`](Directory.Build.props) and [`installer/OpenRemote.iss`](installer/OpenRemote.iss):

- **Product Name:** `OpenRemote`
- **File Version / Product Version:** Matches the release tag (e.g., `0.0.1`)
- **Publisher / Copyright:** `OpenRemote` / `OpenRemote Contributors`

---

## 6. Vulnerability Reporting & Revocation

If a signed OpenRemote release is found to be compromised or vulnerable, please report it privately following [SECURITY.md](SECURITY.md). Affected releases will be pulled, a patched release will be issued, and SignPath Foundation will be notified immediately if certificate revocation is needed.
