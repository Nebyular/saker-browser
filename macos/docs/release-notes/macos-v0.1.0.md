# Saker for macOS 0.1.0 (WebKit 625.2.8)

The first release of Saker for macOS: a native browser for Apple silicon Macs, built on the WebKit that comes with
macOS. It shares Saker's features and behaviour with the Windows version, but no code.

**Requires macOS 27 on an Apple silicon Mac.** This build was tested with WebKit 625.2.8 on macOS 27.2.1. Saker uses
the WebKit macOS provides, so it gets WebKit's security fixes through macOS updates. About Saker shows the WebKit
your Mac is running.

## Install

1. Download `Saker-macos-arm64.dmg`.
2. Open it and drag Saker to Applications.

The app and the disk image are signed with Saker's Developer ID and notarised by Apple.

Saker checks this repository for signed updates when it starts and then every hour. It offers only a newer,
correctly signed build, and can install updates automatically when you quit (Settings › Advanced). To get Development
builds, change the update channel there.

## What's in it

**Browsing**
- Tabs:
  - pinning, muting, reordering, searching and sleeping tabs;
  - reopening closed tabs;
  - restoring your session.
- Address bar with suggestions from history, bookmarks, open tabs and search, plus your own search engines.
- Find in page, zoom, printing and PDF, and the Reading List.
- A start page with favourites.
- A setup assistant that brings in your bookmarks, sets your search engine and suggests extensions.

**Your data**
- Named profiles.
- Import from Safari, Chrome, Edge and Firefox: bookmarks and history, and from Chrome and Edge your search engines and settings.
- History, bookmarks, data export, and clearing browsing data.
- Saved addresses, encrypted with a key kept in your keychain, filled only when you choose Edit › Fill Address.

**Privacy and security**
- No telemetry.
- Third-party cookie blocking, storage partitioning, tracker blocking and Global Privacy Control.
- Private windows.
- HTTPS-only mode and dangerous-site warnings.
- Per-site permissions for camera, microphone, notifications and pop-ups.
- App Sandbox and Hardened Runtime.

**Extensions**
- **Safari web extensions** you install from the App Store.
- **Firefox extensions** from addons.mozilla.org: on an extension's page, choose Add to Saker. Saker checks the package
  against Mozilla's listing and shows you what the extension can access before installing it.
- Password managers, including 1Password with its desktop app.
- Extension toolbar buttons, popups, sidebars, address-bar keywords and themes.

**Media and the web**
- Video and audio:
  - H.264, HEVC, VP9, AAC and Opus;
  - Media Source Extensions and FairPlay;
  - picture in picture, captions, and media keys.
- WebRTC, camera and microphone.
- WebGL and WebGPU.
- Passkeys and service workers.
- Website notifications, shown by macOS.
- Web Inspector and View Source.

**Mac integration**
- Default browser, Dock menu, system spellcheck and input methods.
- Full keyboard access and VoiceOver.
- Help › Send Feedback, which includes your Saker, WebKit and macOS versions.

## Known limitations

- **Some Firefox extensions don't work fully.** WebKit doesn't let extensions block or change requests as they happen
  (blocking webRequest). It also has no proxy, containers, user scripts, developer-tools panels or offscreen documents.
  Ad blockers that use declarativeNetRequest work.
- **Some Safari extensions can't reach their own app**, because only Safari can load an extension's app. Use the
  Firefox version where it exists, as with 1Password.
- **Passkeys work through your password manager.** Saker's own passkey support needs an Apple entitlement that is
  still being requested.
- **Notifications from service workers** (push while the page is closed) aren't supported yet.
- **No Intel Macs.** macOS 27 runs only on Apple silicon.

The full feature list for both platforms, with status, is in [FEATURES.md](https://github.com/Nebyular/saker-browser/blob/main/FEATURES.md).

## Reporting problems

Use Help › Send Feedback in Saker, or [open an issue](https://github.com/Nebyular/saker-browser/issues). Include the
line Send Feedback adds, for example:
`Saker 0.1.0 (WebKit 625.2.8), build 1, WebKit 22625.2.8.11.9, macOS 27.2.1 (26B131), arm64`.

## Files

| File | What it is |
| --- | --- |
| `Saker-macos-arm64.dmg` | The notarised disk image |
| `Saker-update-macos-arm64.json` | The signed update manifest Saker checks |
