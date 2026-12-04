# Saker

Saker is a lightweight browser built on WebKit.

- **Windows** (`windows/`): a C# WinUI 3 shell with real WebKit, reached through its C API, in a child window, plus a native
  extension adapter for Firefox-style extensions. Current release: **Saker 0.1.0 Alpha, Windows x64** (first public development release).
- **macOS** (`macos/`): a native macOS app on the system WebKit. It shares no code with the Windows app. Current release:
  **Saker for macOS 0.1.0 (WebKit 625.2.8)**, Apple silicon, macOS 27. See [macos/README.md](macos/README.md).

Shared features and their status on each platform are tracked in [FEATURES.md](FEATURES.md).

## Stable and development

| You want | Use |
| --- | --- |
| A stable build | A Windows release tagged `vX.Y.Z` |
| Development builds | A Windows release tagged `dev-vX.Y.Z`, marked **Pre-release** |
| Stable source | The `main` branch |
| Development source | The `dev` branch |

- `main` only ever holds released code. Work lands on `dev` through pull requests; a stable release merges `dev` into `main`.
- **Saker updates itself from these releases.** Settings and About offer two channels, **Release** and **Development**, and
  switch the installed browser between them. Saker checks this repository's releases at launch and then every hour. It installs
  only a release whose signed update manifest (`Saker-update-x64.json`) names its channel and a strictly newer version. Branches,
  GitHub's "Pre-release" flag and "Latest" have no say: a release without a valid signature is ignored.
- Each Windows release carries three assets: `Saker-update-x64.json` (signed), `Saker-x64.msi` and `Saker-legacy-x64.zip`.
- macOS releases will use their own tags (`macos-vX.Y.Z`, `macos-dev-vX.Y.Z`), which the Windows updater ignores.

## Building (Windows)

`windows/` holds the app (`fluent/`, solution `SakerBrowser.sln`, Release/x64 in Visual Studio), the native extension adapter
(`native/`), the build, stage and launch scripts (`scripts/`), MSI packaging (`packaging/msi/`), the release signer
(`packaging/release-signer/`) and the update helper source (`updater/SakerUpdateHelper/`).

Not included yet:
- The WebKit engine build: Saker uses its own Windows build of WebKit with project changes. Building the app needs that engine.
- `fluent/Assets/UpdateHelper/SakerUpdateHelper.exe`: publish it from `updater/SakerUpdateHelper/` (self-contained win-x64 single
  file) and place it there. The build only accepts approved helpers listed in `SakerBrowser.csproj` (`SakerSchema3UpdateHelpers`).

## Releases (maintainers)

Releases are signed by the **Windows release** workflow (`.github/workflows/windows-release.yml`), started by hand from `main`.
Upload `Saker-x64.msi` and `Saker-legacy-x64.zip` to a draft release; the workflow picks the next version, checks the files, waits
for approval in the `release-signing` environment, signs `Saker-update-x64.json`, verifies it and publishes. A weekly workflow
re-signs a release before its signed manifest expires.

## Licence

GPL-3.0-or-later. See [LICENSE](LICENSE). WebKit and other third-party components keep their own licences.
