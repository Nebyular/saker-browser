# Milestone 15 test record: named profiles

- Date: 2026-11-30
- Build: branch `m15-named-profiles`, built with `swiftc` from the Command Line Tools, ad-hoc signed. No new
  entitlements or private API: profiles use `WKWebsiteDataStore(forIdentifier:)` and
  `WKWebExtensionController.Configuration(identifier:)`. macOS 27.2.1, Apple Silicon.
- Model: Windows' profiles (`windows/fluent/ProfileManagerUI.cs`, `BrowserProfileCatalog.cs`): one profile runs at a
  time and switching restarts the browser; names 1–80 characters, unique ignoring case; up to 32; no delete.
- Method: unit tests; the running app driven in the background.

## Unit tests

40 tests pass. New: the catalog starts with "Personal" in Saker's own folder; create, rename and select follow the
name rules (trimmed, 1–80 characters, no control characters, unique ignoring case) and the 32-profile limit; other
profiles get `Profiles/<id>/` and a storage identifier; the catalog saves and loads, and a damaged one (here, missing
the first profile) is set aside rather than trusted.

## Manual checks

| Check | Result |
| --- | --- |
| Saker › Profiles… | Lists "Personal — Current profile"; current name field, Create a profile field, Switch to Selected |
| Create "Work" | Listed as "Separate profile"; "Profile created. Choose Switch to Selected to open it."; profiles.json gains the entry |
| Switch to Selected | Saker restarted in Work: window title "Work — New Tab", a "Work" badge, no extensions, empty favourites, and setup at "Step 1 of 8: Your profile" with the name Work |
| Website data | In Work, a test page set a cookie and localStorage marker ("work"); after Saker › Switch to Profile › Personal, the same page showed `cookie=none storage=none` |
| Personal after switching back | Its tabs, uBlock Origin Lite and No Youtube Shorts came back, with a "Personal" badge |
| Work's data | `Profiles/<id>/` has its own session (the marker page), settings, history, bookmarks and Reading List; WebKit keeps its website data under `WebsiteDataStore/<id>` |
| Renaming, and the setup step's rename | Not checked on screen (covered by the catalog tests) |
| The Profiles window's layout | First version clipped its fields; changed to a grid and checked again |

## Notes

- Existing data needed no migration: the first profile is Saker's folder as before.
- Two Saker processes overlap for a moment while switching (the new one starts before the old one quits); they use
  different profile folders and website data stores.
