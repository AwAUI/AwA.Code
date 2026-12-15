# AwA.Code CI, Release & Auto-Update Guide

## 1. Continuous Integration (`.github/workflows/ci.yml`)

Triggered on every push to `main` and every pull request:

- **Cross-platform Build & Test** (`ubuntu-latest`, `macos-latest`, `windows-latest`):
  - Clones sibling `AwAUI` (optionally pinned via repository variable `AWAUI_REF`)
  - Restores the active platform backend + RHI projects
  - Builds `AwA.Code.slnx` in `Release`
  - Runs Native AOT & Trimming analyzers (`EnableAotAnalyzer=true`, `EnableTrimAnalyzer=true`) and fails on any `IL2026`, `IL3050`, or `IL2070`–`IL2095` warning
  - Executes the full `AwA.Code.Tests` suite
- **Extension Host Bundle Verification** (`ubuntu-latest`, Node 24):
  - Builds the locked MIT Code OSS Extension Host bundle via `src/AwA.Code.ExtensionHost/build.mjs`

## 2. Publishing a Release (`.github/workflows/release.yml`)

### Option A: Tag push (recommended)

```bash
git tag v0.2.0            # stable channel
# or:
git tag v0.2.0-beta.1     # prerelease channel
git push origin v0.2.0
```

### Option B: Manual dry-run or release via GitHub Actions

Run **Actions -> Release -> Run workflow**:
- `version`: SemVer without leading `v`, e.g. `0.2.0` or `0.2.0-beta.1`
- `awaui_ref`: optional `AwAUI` tag/branch/SHA (defaults to repository variable `AWAUI_REF` or `main`)
- `include_extension_host`: bundle `extension-host/` (default `true`)
- `dry_run`: when `true`, builds and uploads all platform packages + `SHA256SUMS.txt` + `update-manifest.json` as workflow artifacts without publishing a GitHub Release

### Release Artifacts

Each release builds Native AOT binaries across 6 desktop targets, publishing **both native platform installers** (for end-user installation) and **archive payloads** (for portable usage and the built-in in-app auto-updater):

| RID | Native Installer(s) | Auto-Update / Portable Archive |
| --- | --- | --- |
| `win-x64` | `AwA.Code-Setup-<ver>-win-x64.exe` *(Inno Setup User Setup -> `%LOCALAPPDATA%\Programs\AwA Code`, no UAC, compatible with in-app auto-update)* | `AwA.Code-<ver>-win-x64.zip` |
| `win-arm64` | `AwA.Code-Setup-<ver>-win-arm64.exe` *(Inno Setup User Setup)* | `AwA.Code-<ver>-win-arm64.zip` |
| `osx-arm64` | `AwA.Code-<ver>-osx-arm64.dmg` *(Signed & notarized DMG with `AwA Code.app` + `Applications` drag-to-install)* | `AwA.Code-<ver>-osx-arm64.zip` |
| `osx-x64` | `AwA.Code-<ver>-osx-x64.dmg` *(Signed & notarized DMG)* | `AwA.Code-<ver>-osx-x64.zip` |
| `linux-x64` | `AwA.Code-<ver>-linux-x64.deb`, `AwA.Code-<ver>-linux-x64.rpm` *(installs to `/opt/awa-code` + `/usr/bin/awacode` + `/usr/bin/awa-code` + desktop icon)* | `AwA.Code-<ver>-linux-x64.tar.gz` |
| `linux-arm64` | `AwA.Code-<ver>-linux-arm64.deb`, `AwA.Code-<ver>-linux-arm64.rpm` | `AwA.Code-<ver>-linux-arm64.tar.gz` |

Plus:
- `SHA256SUMS.txt`: SHA-256 digests for every installer and archive
- `update-manifest.json`: Structured release metadata consumed by AwA.Code's built-in updater (includes `installers[]` per RID alongside the primary update archive)

### macOS Developer ID Signing & Apple Notarization

To produce Gatekeeper-trusted notarized `AwA Code.app` releases on macOS (`osx-arm64` / `osx-x64`), configure these GitHub Actions Secrets on `AwAUI/AwA.Code`:

| Secret | Purpose |
| --- | --- |
| `APPLE_CERTIFICATE_P12_BASE64` | Base64-encoded **Developer ID Application** `.p12` certificate (with private key) |
| `APPLE_CERTIFICATE_PASSWORD` | Password used when exporting the `.p12` file |
| `APPLE_ID` | Apple ID email for `xcrun notarytool` |
| `APPLE_TEAM_ID` | 10-character Apple Developer Team ID |
| `APPLE_APP_SPECIFIC_PASSWORD` | App-Specific Password generated at `appleid.apple.com` |
| `MACOS_CODESIGN_IDENTITY` *(optional)* | Override signing identity name (auto-detected from `.p12` by default) |

Exporting `.p12` from macOS Keychain Access & uploading to GitHub Secrets:

```bash
# After exporting "Developer ID Application: ... (<TEAM_ID>)" as developer-id.p12 from Keychain Access:
base64 -i developer-id.p12 | tr -d '\n' | gh secret set APPLE_CERTIFICATE_P12_BASE64 --repo AwAUI/AwA.Code
gh secret set APPLE_CERTIFICATE_PASSWORD --repo AwAUI/AwA.Code
```

When `APPLE_CERTIFICATE_P12_BASE64` is absent, `release.yml` falls back to ad-hoc signing (`-`) so dry-runs still succeed. When all 5 secrets are present, `release.yml` imports the `.p12` into an ephemeral keychain, signs with Hardened Runtime ([assets/macos/entitlements.plist](../assets/macos/entitlements.plist)), submits to Apple `notarytool --wait`, staples the ticket via `xcrun stapler staple`, and deletes the temporary keychain automatically.

## 3. Built-in Auto-Update & Settings

AwA.Code checks GitHub Releases (`AwAUI/AwA.Code`) or a custom `update-manifest.json` endpoint:

- **`update.mode`**:
  - `default`: check on startup & every 4 hours, auto-download and SHA-256 verify in the background, prompt to restart
  - `start`: check once on startup and prompt before downloading
  - `manual`: only check when invoked manually (`检查更新...` / `update.checkForUpdates`)
  - `none`: disable update checks
- **`update.channel`**: `stable` (default) or `prerelease`
- **`update.showReleaseNotes`**: show release notes notification after updating
- **`update.feedUrl`**: optional custom HTTPS (or loopback HTTP) GitHub API or `update-manifest.json` feed URL (also overridable via `AWACODE_UPDATE_URL`)
- CLI / environment disable switch: `--disable-updates` or `AWACODE_DISABLE_UPDATES=1`
