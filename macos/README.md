# Saker for macOS (planned)

A native macOS app. It shares **no code** with the Windows app in `windows/`; only behaviour, branding and the feature list
are shared.

## Decisions already made

- **Engine:** the system WebKit (`WKWebView`), not a custom WebKit build.
- **App:** Swift with the native macOS UI (SwiftUI and AppKit where needed). Nothing from the Windows shell is ported.
- **Extensions:** Safari web extensions through the system WebKit's web-extension support (`WKWebExtension`), not the
  Windows Firefox adapter.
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
- **Distribution:** a signed and notarised `.app` in a `.dmg`, Apple Silicon and Intel.
- **Licence:** GPL-3.0-or-later, like the rest of the repository.
