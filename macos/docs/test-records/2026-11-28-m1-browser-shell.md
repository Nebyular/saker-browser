# Milestone 1 test record: window, tabs, address bar, navigation

- Date: 2026-11-28
- Build: branch `m1-browser-shell`, built with `swiftc` from the Command Line Tools (Xcode not installed), ad-hoc signed
  with `Saker/Saker.entitlements` (App Sandbox, Hardened Runtime). macOS 27.2.1, Apple Silicon.
- Method: unit tests, plus driving the running app with real keyboard and mouse input.

## Unit tests

`SakerTests/AddressResolverTests.swift`: 9 tests, all pass (run as a Swift package against the same sources).

## Manual checks

| Check | Result |
| --- | --- |
| Launch opens a window with one blank tab, address bar focused | Pass |
| `example.com` + Return loads `https://example.com/` inside the sandbox; tab title updates | Pass |
| ⌘L focuses and selects the address bar; a search loads DuckDuckGo results | Pass |
| ⌘[ / ⌘] go back and forward; toolbar buttons enable accordingly | Pass |
| `javascript:alert(1)` is refused with "This address type is not supported."; typed text kept | Pass |
| Escape restores the page address | Pass |
| ⌘T opens a tab with the address bar focused; ⌃Tab, ⌃⇧Tab, ⌘2, ⌘9 switch tabs | Pass |
| `target=_blank` link opens a tab next to the opener, showing its address | Pass |
| `window.open` from a click opens a tab next to the opener | Pass (after fix) |
| `window.open` 1.5 s after a click (no user gesture) is blocked | Pass |
| A website-opened tab calling `window.close()` closes | Pass |
| ⌘W closes the tab; closing the last tab with its close button closes the window | Pass |
| ⌘N opens a new window | Pass |
| ⌘-click and middle-click open background tabs in order after the opener; plain click navigates in place | Pass |
| ⌘-click on a `target=_blank` link opens a background tab; ⌘⇧-click opens and switches to the tab | Pass |
| example.com follows the system dark appearance (prefers-color-scheme) | Pass |

## Fixed during testing

- The address bar could not take focus from the web view (SwiftUI `@FocusState` in the toolbar): replaced with an
  AppKit `NSTextField` (`AddressField.swift`).
- Website-opened tabs showed an empty, focused address bar: they now show their page address.
- The selected tab's highlight was too faint.

## Not tested

- Building, running or testing from Xcode (`xcodebuild`); the project file has only been linted.
- Native form controls, VoiceOver, keyboard focus order, Intel (not supported on macOS 27).
- Reload/Stop buttons and ⌘R / ⌘. were not exercised separately.
