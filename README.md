# Saker

Saker is a lightweight web browser built on WebKit, for macOS and Windows. Each version is a native app: SwiftUI and AppKit on
the Mac, WinUI 3 on Windows. They share features and behaviour, not code.

Saker is in **early alpha**. Expect rough edges, and keep another browser at hand.

| macOS | Windows |
| --- | --- |
| ![Saker on macOS](docs/images/macos.png) | ![Saker on Windows](docs/images/windows.png) |

## Get Saker

| | Needs | Status |
| --- | --- | --- |
| **macOS** | macOS 27, Apple silicon | On the [releases page](https://github.com/Nebyular/saker-browser/releases). Signed and notarised, updates itself |
| **Windows** | Windows 11, x64 | On the [releases page](https://github.com/Nebyular/saker-browser/releases). Updates itself. The installer isn't code-signed yet, so Windows warns you about an unknown publisher |

## Features

What each platform has, and what is still missing, is in [FEATURES.md](FEATURES.md). New features reach the development builds
first, so the released version can be behind this list.

**Browsing**
- Tabs you can group, colour, pin, mute, search and put to sleep. Your session comes back after a restart
- Bookmarks, history and a reading list
- Downloads that pause and resume, even after restarting Saker, if the server allows it
- Search providers of your choice. None is set until you pick one
- Separate profiles, find in page, zoom, printing, and pages that follow light and dark mode

![Downloads in Saker on Windows](docs/images/windows-downloads.png)

**Privacy and security**
- No telemetry
- Private windows that keep their website data in memory only
- Third-party cookies blocked, and embedded sites kept apart from each other
- Global Privacy Control on by default, and an optional HTTPS-only mode
- Sound doesn't play by itself unless you allow it
- Web pages run in sandboxed processes, and updates install only with a valid signature

**Sync**
- Saker Sync keeps your profiles the same on Macs and PCs, end-to-end encrypted, through
  [your own server](https://github.com/Nebyular/saker-sync-server)

**Extensions**
- Firefox extensions from addons.mozilla.org or a file, with a permission review first. Not every extension works yet
- On macOS, Safari web extensions from the App Store too

**Only on macOS for now**
- A PDF viewer, and read-only browsing of FTP, FTPS and SFTP servers

## Speed, memory and battery

Saker tries to do little when you aren't using it:

- Tabs you haven't used for an hour go to sleep and free their memory. You can change the time or turn it off. Tabs playing media
  stay awake
- With Low Power Mode on a Mac, or battery saver on Windows, unused tabs sleep after five minutes
- Saker cuts its own background checks when idle. On macOS it leaves App Nap on and lets the system group its timers

Measured on our own machines, so treat these as a guide:

| | macOS | Windows |
| --- | --- | --- |
| Start, when opened recently | about 0.5 s | about 1.1 s |
| Memory, one tab | 137 MiB | 121 MiB |
| Memory, ten tabs | 263 MiB | 322 MiB |
| Processor when idle, ten tabs | under 1% of a core | about 1.2% of a core |
| Speedometer 3.1 | 41.9 | 21.0 |

The two columns come from different computers and methods, so they don't compare with each other. Extensions add memory. On the
same PC, Edge scored 28.0 in Speedometer, so Windows has catching up to do. Battery life hasn't been measured yet.

## The engine

- **macOS** uses the WebKit that comes with macOS, so Apple's updates keep it current.
- **Windows** has no system WebKit, so Saker brings its own build, reached through WebKit's C API. It is a pinned development version;
  a regular schedule for engine security updates is still to come.

## Stable and development

| You want | Use |
| --- | --- |
| A stable build | A release tagged `macos-vX.Y.Z` (macOS) or `vX.Y.Z` (Windows) |
| Development builds | A release tagged `macos-dev-vX.Y.Z` or `dev-vX.Y.Z`, marked **Pre-release** |
| Stable source | The `main` branch |
| Development source | The `dev` branch |

- `main` only ever holds released code. Work lands on `dev` through pull requests; a stable release merges `dev` into `main`.
- **Saker updates itself from these releases.** Settings and About offer two channels, **Release** and **Development**, and
  switch the installed browser between them. Saker checks this repository's releases at launch and then every hour. It installs
  only a release whose signed update manifest (`Saker-update-x64.json` on Windows) names its channel and a strictly newer version. Branches,
  GitHub's "Pre-release" flag and "Latest" have no say: a release without a valid signature is ignored.
- Each Windows release carries three assets: `Saker-update-x64.json` (signed), `Saker-x64.msi` and `Saker-legacy-x64.zip`.
- macOS releases use their own tags, `macos-vX.Y.Z` (Release) and `macos-dev-vX.Y.Z` (Development), which the Windows updater ignores.
  See [macos/README.md](macos/README.md).

## Building

For macOS, see [macos/README.md](macos/README.md).

### Windows

`windows/` holds the app (`fluent/`, solution `SakerBrowser.sln`, Release/x64 in Visual Studio), the native extension adapter
(`native/`), the build, stage and launch scripts (`scripts/`), MSI packaging (`packaging/msi/`), the release signer
(`packaging/release-signer/`) and the update helper source (`updater/SakerUpdateHelper/`).

Not included yet:
- The WebKit engine build: Saker uses its own Windows build of WebKit with project changes. Building the app needs that engine.
- `fluent/Assets/UpdateHelper/SakerUpdateHelper.exe`: publish it from `updater/SakerUpdateHelper/` (native AOT, win-x64; needs the
  Visual Studio C++ x64 build tools) and place it there. The build only accepts approved helpers listed in `SakerBrowser.csproj` (`SakerSchema3UpdateHelpers`).

## Releases (maintainers)

Releases are signed by the **Windows release** workflow (`.github/workflows/windows-release.yml`), started by hand from `main`.
Upload `Saker-x64.msi` and `Saker-legacy-x64.zip` to a draft release; the workflow picks the next version, checks the files, waits
for approval in the `release-signing` environment, signs `Saker-update-x64.json`, verifies it and publishes. A weekly workflow
re-signs a release before its signed manifest expires.

## Licence

GPL-3.0-or-later. See [LICENSE](LICENSE). WebKit and other third-party components keep their own licences.
