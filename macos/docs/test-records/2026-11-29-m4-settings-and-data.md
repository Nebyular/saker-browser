# Milestone 4 test record: settings, start page, clearing data, printing

- Date: 2026-11-29
- Build: branch `m4-settings-and-data`, built with `swiftc` from the Command Line Tools (Xcode not installed), ad-hoc
  signed with `Saker/Saker.entitlements` (App Sandbox, Hardened Runtime, and now `com.apple.security.print`,
  added with the user's approval). macOS 27.2.1, Apple Silicon.
- Method: unit tests, plus driving the running app (keyboard, mouse and menus) against a local test server on
  127.0.0.1, and reading `settings.json` in the app container.

## Unit tests

22 tests pass, 4 of them new:
- `AddressResolverTests.withoutAProviderSearchesAreRefusedButAddressesWork`.
- `SettingsTests`: defaults match Windows (no provider, restore on, 90 days); older or partial settings files load;
  the 90-day default removes older visits when a file is loaded; settings persist; restore turned off restores
  nothing; clearing history by time range.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| First-launch setup | Shown once in the first window: search provider (default "None — addresses only") and restore toggle; Skip for now | Pass |
| Search provider | With none, a typed search is refused: "Choose a search provider in Settings before submitting a search." | Pass |
| | Settings (⌘,) lists None, DuckDuckGo, Google, Bing, Brave Search; choosing DuckDuckGo takes effect at once | Pass |
| Settings | Restore toggle and history retention ("Keep history until I clear it", "Remove visits older than 90 days") shown; saved to `settings.json` | Pass |
| Start page | A blank tab shows "New tab", the provider hint, Bookmarks/History/Settings buttons and Favourites (bookmarks) | Pass |
| Clear Browsing Data | ⇧⌘⌫ opens it; with "Cookies and website data" for the last hour, a cookie set by the test page is gone after reload | Pass |
| Print | Without the print entitlement macOS refused ("This application does not support printing") | Fixed |
| | File › Print… opens the system print panel with a non-blank preview and the PDF menu; cancelled without printing | Pass |

## Fixed during testing

- Printing needs `com.apple.security.print` in the sandbox (added after asking).
- The Clear Browsing Data window kept "Cleared." from its last use and had empty space; it now resets and fits.
- The File menu read "New Saker Window" after the window group got a title; it reads "New Window" again.

## Not tested

- Saving a PDF through the print panel's PDF menu, and actually printing.
- The start page's Bookmarks/History/Settings buttons and clicking a favourite.
- Clearing cached files on its own, and the other time ranges (covered for history by unit tests).
- The first click on Clear Data once seemed not to register; a single click worked on retry and could not be
  reproduced.
- Building, running or testing from Xcode.
