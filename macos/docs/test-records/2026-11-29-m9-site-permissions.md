# Milestone 9 test record: website permissions and site data

- Date: 2026-11-29
- Build: branch `m9-site-permissions`, built with `swiftc` from the Command Line Tools, ad-hoc signed. Entitlements
  added with the user's approval: `com.apple.security.device.camera`, `com.apple.security.device.audio-input`
  (with usage descriptions). macOS 27.2.1, Apple Silicon.
- Method: unit tests; the running app with real input against a local test server; the user answered macOS's own
  camera prompt (Allow) — the camera itself was never turned on, because Saker's prompt was answered with Block.

## Unit tests

31 tests pass; new `SitePermissionTests`: origin keys drop default ports; a remembered answer replaces the previous
one; answers persist and can be forgotten.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| Camera prompt | `getUserMedia({video:true})` after a click: macOS asked once for the app; then Saker asked "Allow camera access? 127.0.0.1 wants to use your camera." with Remember for this site, Allow once, Block, Not now | Pass |
| | Block with Remember for this site: the page got NotAllowedError | Pass |
| | After a reload, asking again was refused without a prompt | Pass |
| Settings › Websites | Lists "http://127.0.0.1:8765 — Camera: Blocked" and the sites storing data (127.0.0.1, example.com, localhost, neverssl.com) | Pass |
| | Remove deletes the remembered answer; Remove on localhost removes its stored data from the list | Pass |
| Settings | Split into General, Privacy & Security, Websites and Advanced tabs; the window is compact again | Pass |
| Location | `getCurrentPosition` is refused at once ("User denied") with no prompt: the system WebKit has no public API for an app to grant location on macOS. The location entitlement was removed again | Not possible |

## Fixed during testing

- Allow once was the default button; Not now is now the default (Return), as on Windows. Not re-checked on screen.

## Not tested

- Microphone and camera-plus-microphone requests; Allow once and a remembered Allow (the camera would turn on).
- Remembered answers in a private window (kept only for the window).
- Building, running or testing from Xcode.
