# Milestone 6 test record: system integration and developer tools

- Date: 2026-11-29
- Build: branch `m6-system-integration`, built with `swiftc` from the Command Line Tools (Xcode not installed), ad-hoc
  signed with `Saker/Saker.entitlements`; `Saker-Info.plist` (http/https URL types, HTML document type) merged into
  the bundle's Info.plist. macOS 27.2.1, Apple Silicon.
- Method: unit tests; `open -a Saker.app <url|file>` to send links and files as other apps do; driving the running app
  with real keyboard and mouse input against a local test server on 127.0.0.1 and https://example.com; log stream and
  session file.

## Unit tests

23 tests pass. `AddressResolverTests` now expects `mailto:` to become a request to open another app, and `blob:`,
`view-source:` and credential-bearing addresses to be refused.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| Links from other apps | `open -a Saker.app http://…` opens one tab in the existing window (log: delivered once) | Pass (after fix) |
| Files from other apps | `open -a Saker.app file.html` opens the file in a new tab and it loads inside the sandbox | Pass |
| Open File | ⌘O, choose an HTML file: it loads in the blank tab; a file icon replaces the padlock | Pass |
| Other apps' links | Clicking a `mailto:` link asks "Open “Mail”? This “mailto:” link opens in Mail, outside Saker." (cancelled) | Pass |
| | A script redirect to `mailto:` 1.5 s after a click is blocked without a prompt | Pass |
| Padlock | Plain HTTP shows an open padlock; https://example.com shows "Connection is secure" | Pass |
| | Show Certificate opens the macOS certificate panel (example.com, valid) | Pass |
| View Source | ⌥⌘U shows the original HTML, including non-Latin text, in its own window; ⌘W closes it | Pass |
| Full screen | `element.requestFullscreen()` fills the screen; Escape returns to the window | Pass |
| Settings | "Default browser" and "Developer" sections shown; the Web Inspector switch saves `allowWebInspector` (set back to off) | Pass |
| Telemetry | Saker's code makes no network requests of its own (only page loads and downloads) | Code review |

## Fixed during testing

- SwiftUI opened an empty window for each incoming link, and the app delegate opened the link again; now browser
  windows claim incoming links (`handlesExternalEvents(preferring:)`) and only that path handles them.
- A Swift 6 data-race error in the source window appeared only in a full compile; builds now always fully compile.

## Not tested

- The "Make Saker the Default Browser" button (it changes the user's system setting; macOS asks for confirmation).
- Inspecting a page from Safari's Develop menu with the switch on.
- Opening links from other apps when no Saker window is open; PDF files from other apps (not declared yet).
- Building, running or testing from Xcode.
