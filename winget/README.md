# WinGet Submission Guide (`OpenRemote.OpenRemote`)

These manifest files are pre-configured templates matching `OpenSMB`'s WinGet submission setup. **Do not submit them until your first GitHub Release (`v0.0.1`) is live.**

## Checklist Before Submitting the First PR to `microsoft/winget-pkgs`

1. Create the GitHub repo `https://github.com/yeasir19/OpenRemote` (must be **public**).
2. Push your code to `main`, then create and push the release tag:
   ```powershell
   git tag v0.0.1
   git push origin main --tags
   ```
3. Wait for `.github/workflows/release.yml` to finish building and publishing:
   - `OpenRemote-Setup-x64.exe` (+ `.sha256`)
   - `OpenRemote-Setup-x86.exe` (+ `.sha256`)
4. **Update `InstallerSha256`** in `manifests/0.0.1/OpenRemote.OpenRemote.installer.yaml` with the **UPPERCASE** SHA-256 hashes from `OpenRemote-Setup-x64.exe.sha256` and `OpenRemote-Setup-x86.exe.sha256` (and verify `ReleaseDate`).
5. **Double-check `ProductCode`:** `OpenRemote.iss` sets `AppId={{D5516780-156F-4AE0-8A1D-DD4CE3815C1D}`, so the WinGet `ProductCode` **must** remain `{D5516780-156F-4AE0-8A1D-DD4CE3815C1D}_is1`.
6. **Validate & Submit:**
   Copy the 3 YAML files into a fork of `microsoft/winget-pkgs` under:
   ```text
   manifests/o/OpenRemote/OpenRemote/0.0.1/
   ```
   Validate locally before opening the PR:
   ```powershell
   winget validate --manifest .\winget\manifests\0.0.1
   ```
   *(Or use `wingetcreate submit` once published.)*
7. **Automate Future Releases:**
   After your first WinGet PR is merged, add a GitHub Personal Access Token (`public_repo` scope on your `winget-pkgs` fork) as the repository secret **`WINGET_TOKEN`**. Future `v*` tags will automatically trigger `winget-releaser` in `.github/workflows/release.yml`.

## Keep Version Numbers in Sync

When releasing a new version (e.g., `0.1.0`), update:
- `Directory.Build.props` (`<Version>`, `<AssemblyVersion>`, `<FileVersion>`)
- `src/OpenRemote.Core/Config/AppConfig.cs` (`AppInfo.Version`)
- `installer/OpenRemote.iss` (`MyAppVersion`)
- `CHANGELOG.md`
