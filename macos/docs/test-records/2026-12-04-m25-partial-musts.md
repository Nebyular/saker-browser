# Milestone 25 test record: leave-page warning, pop-up notice, custom search engines, favourites

- Date: 2026-12-04
- Build: branch `m25-partial-musts`, Debug, built with Xcode (`xcodebuild -scheme Saker build`). macOS 27.2.1, Apple Silicon.
- Method: unit tests (68 pass, 7 new), plus driving the running app against a local test server on 127.0.0.1:8765.

## Results

| Area | Check | Result |
| --- | --- | --- |
| Leave-page warning | A page with a beforeunload handler, after typing in its textarea: clicking a link shows the sheet "Leave this page?" "127.0.0.1: Changes you made may not be saved." with Stay (default) and Leave | Pass |
| | Stay keeps the page and the typed text | Pass |
| | Closing that tab with its close button shows the same sheet; it stays up past the 2-second answer timeout; Leave closes only that tab | Pass |
| | A tab with no unsaved changes closes at once with ⌘W (unit test: only that tab closes) | Pass |
| ⌘W | Found during testing: ⌘W closed the whole window, because on macOS 27 SwiftUI keeps its own File › Close (⌘W) in place of Saker's Close Tab command, which never ran (checked with temporary logging). Browser windows now handle ⌘W (close tab) and ⇧⌘W (close window) in Saker's key monitor | Fixed |
| Pop-up notice | A page calling `window.open` 0.5 s after load, without a click: WebKit blocks it, and the bar "Pop-up blocked. 127.0.0.1 tried to open a window." shows Open Pop-up, Always Allow on This Site and Dismiss | Pass |
| | Open Pop-up opens the blocked address in a new tab after the page | Pass |
| | Always Allow on This Site opens it; after reloading, the page's own `window.open` succeeds (page shows "opened", the pop-up opens as a tab) and no bar shows | Pass |
| | Settings › Websites lists "http://127.0.0.1:8765, Pop-ups: Allowed"; Remove clears it | Pass |
| Custom search engines | Settings › General › Custom Search Engines…: `http://example.com/?q=%s` is refused with the explanation | Pass |
| | `https://Example.com/?q={searchTerms}` is added as `https://example.com/?q={searchTerms}` and listed in the Search provider menu after the built-in providers | Pass |
| | With it chosen, typing "saker test" in the address bar opens `https://example.com/?q=saker%20test` | Pass |
| | Removing it returns the list to "None added yet."; the provider was set back to Bing | Pass |
| | Unit tests: Windows' template rules (HTTPS only, one whole `{searchTerms}` query value, no credentials, fragments, macros, `%s`, dot segments, encoded host, control or brace bytes, more than 16 parameters), queries never change the host, a removed engine refuses searches instead of falling back, engines are saved and re-checked when settings load | Pass |
| Favourites start page | A new tab shows the first eight bookmarks as Favourites; clicking "Find test page" opens it in that tab | Pass |

## Not verified

- Closing a window (red button or ⇧⌘W) or quitting does not ask pages about unsaved changes; only tab closes and
  navigations do.
- Typing a new address over a page with unsaved changes (only following a link was checked).
- Pop-ups from frames inside the page, and pages that replace `window.open` themselves.
- A private window's pop-up permission (kept only for the window).
- The first-launch setup step with a custom engine chosen.

## Note on testing

The earlier window's test tabs (from previous milestones) were lost when ⌘W closed the whole window before the fix.
