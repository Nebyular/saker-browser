# Milestone 5 test record: tab management, private windows, crash recovery

- Date: 2026-11-29
- Build: branch `m5-tabs-and-windows`, built with `swiftc` from the Command Line Tools (Xcode not installed), ad-hoc
  signed with `Saker/Saker.entitlements`. macOS 27.2.1, Apple Silicon.
- Method: unit tests, driving the running app with real keyboard and mouse input against a local test server on
  127.0.0.1, reading `history.json` and `session.json`, and ending one WebKit content process to simulate a crash.

## Unit tests

23 tests pass; new: older session files without the `pinned` flag still load, and the flag round-trips.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| Tab menu | Right-click a tab: Reload, Duplicate, Pin Tab, Close Tab, Close Other Tabs, Close Tabs to the Right, Reopen Closed Tab | Pass |
| Pinned tabs | Pin Tab moves the tab to the start with a pin and no close button | Pass |
| | Pinned state is saved and restored with the session | Pass |
| Duplicate | Opens a copy right after the tab and selects it | Pass |
| Reorder | Dragging a tab onto another moves it there | Pass |
| Close others | Keeps the chosen tab and pinned tabs | Pass |
| Search tabs | ⇧⌘A, type part of a title, Return switches to the match | Pass |
| Load failure | An unreachable address shows "Can't open this page" with the system's reason and Retry | Pass |
| Page crash | Ending the tab's content process shows "Page renderer stopped … Reload to recover." with Reload page; Reload page brings the page back | Pass |
| | The crashed tab keeps its address and shows no start page | Pass (after fix) |
| Private window | ⇧⌘N opens a window marked Private (badge, tinted strip, "Private —" title) | Pass |
| | A cookie set in a private window is not visible in a normal window | Pass |
| | Pages visited in a private window are not added to history; private windows are not saved in the session or restored | Pass |
| | ⌘N from a private window opens a normal window | Pass |
| Session | A window opened with ⌘N is saved in the session | Pass (after fix) |

## Fixed during testing

- A window opened with ⌘N was sometimes not registered with its model, so it was left out of the session (and of
  Control-Tab handling). Windows now register when their view joins the window.
- After a crash the tab lost its address and showed the start page behind the error bar.

## Not tested

- That a private window's data is gone after it closes (each private window has its own in-memory store; a new
  private window starts empty by construction, not checked).
- Close Tabs to the Right; Unpin; dragging between pinned and unpinned tabs (refused by design).
- After a failed load the address bar still shows the previous page, not the address that failed.
- Building, running or testing from Xcode.
