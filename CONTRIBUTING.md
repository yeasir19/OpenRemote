# Contributing to OpenRemote

Thank you for your interest in contributing to **OpenRemote**!

## Getting Started

### Prerequisites
- Windows 10 or Windows 11 (x64 or x86)
- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- Optional: [Inno Setup 6](https://jrsoftware.org/isdl.php) (to compile Windows installers)

### Build & Test Locally

```powershell
git clone https://github.com/yeasir19/OpenRemote.git
cd OpenRemote

# Build solution (Release)
dotnet build OpenRemote.sln -c Release

# Run unit & integration test suite (standalone console runner)
dotnet run --project tests\OpenRemote.Tests\OpenRemote.Tests.csproj -c Release --no-build

# Run desktop app
dotnet run --project src\OpenRemote.Server\OpenRemote.Server.csproj -c Release
```

> **Note:** `OpenRemote.Tests` is a standalone console executable (not VSTest/xUnit), so run it with `dotnet run --project tests\OpenRemote.Tests\OpenRemote.Tests.csproj -c Release --no-build`.

## Making Changes

1. **Fork** the repository and create a descriptive branch from `main` (e.g. `fix/trackpad-scroll` or `feat/custom-macro-keys`).
2. Follow the repository's `.editorconfig` and `.gitattributes` formatting rules.
3. Keep labels and UX simple and user-friendly (for example, keep the label **`TrackPad`** consistent).
4. Add or update tests in `tests/OpenRemote.Tests/Program.cs` for any `OpenRemote.Core` or server logic changes.
5. Ensure `dotnet build OpenRemote.sln -c Release` succeeds with **0 warnings and 0 errors** and all tests pass.
6. If you modify files under `src/OpenRemote.Server/Web/wwwroot/client/`, bump `CACHE_NAME` in `sw.js`.
7. Do **not** commit `bin/`, `obj/`, `publish/`, `dist/`, `config.json`, `sessions.json`, TLS certs, or `.log` files.
8. Open a **Pull Request** against `main` describing the problem, your approach, and how you tested it.

## Licensing

By contributing, you agree that your contributions to OpenRemote will be licensed under the [MIT License](LICENSE).
