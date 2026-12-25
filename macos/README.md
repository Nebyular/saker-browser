# Saker for macOS

A native macOS app. It shares **no code** with the Windows app in `windows/`; only behaviour, branding and the feature list
are shared.

Current release: **Saker for macOS 0.1.0 (WebKit 625.2.8)**, for Apple silicon Macs with macOS 27. Download
`Saker-macos-arm64.dmg` from the [`macos-v0.1.0` release](https://github.com/Nebyular/saker-browser/releases/tag/macos-v0.1.0).
Development builds are newer, currently 0.1.2, and are marked Pre-release on the
[releases page](https://github.com/Nebyular/saker-browser/releases).

## Building

Open `Saker.xcodeproj` in Xcode (macOS 27 SDK) and run the `Saker` scheme, or:

```
xcodebuild -project Saker.xcodeproj -scheme Saker build
xcodebuild test -project Saker.xcodeproj -scheme Saker -destination 'platform=macOS'
```

Releases are made with `tools/release/make-dmg.sh` (Developer ID signing and notarisation) and
`tools/release/sign-update.swift` (the signed update manifest). Release notes are in `docs/release-notes/`.

## Versions

The version is plain `X.Y.Z`; that is what tags, update manifests and the updater compare. Where it is shown, the WebKit
version follows in brackets: `Saker 0.1.0 (WebKit 625.2.8)`. Saker uses the system WebKit, so About shows the WebKit the
Mac is running. Release titles leave it out (`Saker for macOS 0.1.1`), because Saker doesn't contain WebKit.
Development builds add the word and the source commit: `Saker 0.1.1 Development (WebKit 625.2.8, a1b2c3d)`.

## Decisions already made

- **Engine:** the system WebKit (`WKWebView`), not a custom WebKit build.
- **App:** Swift with the native macOS UI (SwiftUI and AppKit where needed). Nothing from the Windows shell is ported.
- **Extensions:** Safari web extensions, and Firefox extensions from addons.mozilla.org, through the system WebKit's
  web-extension support (`WKWebExtension`), not the Windows Firefox adapter.
- **Feature parity:** `features.yaml` at the repository root is the single list for both platforms. Every macOS feature
  updates its `macos` status there, and `FEATURES.md` is regenerated with `tools/features/generate.py`. A feature that is
  shared should behave the same on both platforms; deliberate differences go in its `differences` field.
- **Branches:** `main` holds released code only; work lands on `dev` through pull requests.
- **Releases and tags:** macOS uses its own tags, `macos-vX.Y.Z` (Release) and `macos-dev-vX.Y.Z` (Development), so the
  Windows updater ignores them. macOS versions are independent of Windows versions.
- **Updates:** two channels, Release and Development, switchable in the app, with signed release manifests. The Windows
  design (signed manifest, strictly newer versions, channel in the signed payload, explicit return to Release) is in
  `windows/fluent/GitHubUpdateProtocol.cs`, `GitHubUpdateClient.cs` and `SakerUpdateUI.cs`; the macOS updater should keep
  the same guarantees with macOS-native installation.
- **Distribution:** a signed and notarised `.app` in a `.dmg`. macOS 27 is the minimum, so Apple silicon only.
- **Licence:** GPL-3.0-or-later, like the rest of the repository.
