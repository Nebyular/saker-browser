# Milestone 3 test record: history, bookmarks, suggestions, session

- Date: 2026-11-29
- Build: branch `m3-browsing-data`, built with `swiftc` from the Command Line Tools (Xcode not installed), ad-hoc
  signed with `Saker/Saker.entitlements` (App Sandbox, Hardened Runtime). macOS 27.2.1, Apple Silicon.
- Method: unit tests, plus driving the running app with real keyboard and mouse input against a local test server
  on 127.0.0.1, and reading the saved files in the app container
  (`~/Library/Containers/io.github.nebyular.saker/Data/Library/Application Support/Saker/`).

## Unit tests

18 tests pass, 7 of them new:
- `BrowsingDataRulesTests`: only http(s) pages without credentials are recorded; every query word must match;
  suggestion ranking (address prefix, then bookmarks, then visit count and recency), limit and uniqueness.
- `ProfileStoreTests`: history, bookmarks, folders and session survive reopening the store; the saved session is
  handed out once; a damaged file is set aside, not overwritten; history search, delete and clear.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| History | Visits are recorded with titles, newest first, in History (⌘Y) | Pass |
| | Search filters by title or address; Delete removes the selected visit | Pass |
| | Clear History asks first ("Remove saved page visits…") and empties the list | Pass |
| | History survives quitting and relaunching | Pass |
| Suggestions | Typing part of an address shows matching history entries with titles | Pass |
| | ↓/↑ highlight entries; Return opens the highlighted one | Pass |
| Bookmarks | ⌘D opens the editor with the page title; name and folder are saved; the toolbar star fills | Pass |
| | Bookmarks (⌥⌘B) lists folder, title and address; double-click opens it in a new tab of the browser window | Pass |
| Reopen closed tab | ⌘⇧T brings the tab back in place; Back works in the reopened tab | Pass |
| Session restore | Quitting saves both windows; relaunching restores both, with the selected tabs | Pass |
| | The restored selected tab keeps its back/forward history (Forward enabled after restore) | Pass |
| | Restoring adds no new history visits | Pass (after fix) |
| Windows | ⌘W closes the History window without touching browser tabs | Pass (after fix) |

## Fixed during testing

- ⌘W did nothing in the History and Bookmarks windows (Close Tab was disabled there); it now closes the window.
- Delete and Open stayed enabled after the selected rows were deleted.
- Restoring a session recorded each restored page as a new visit.

## Not tested

- Large sessions (Windows was tested with 500 tabs); deferred loading of background tabs was checked only on a
  small session.
- Suggestions from bookmarks in the running app (covered by unit tests only); clicking a suggestion with the mouse.
- Editing or removing a bookmark from the editor; bookmark folder suggestions.
- ⌘Q itself (the test tool may not send it); quitting was done from the Saker menu, which goes through the same
  `applicationShouldTerminate`.
- Building, running or testing from Xcode.
