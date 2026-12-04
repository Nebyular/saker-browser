# Milestone 13 test record: dangerous-site warnings, Reading List, Import Browsing Data

- Date: 2026-11-30
- Build: branch `m13-safety-and-reading`, built with `swiftc` from the Command Line Tools, ad-hoc signed. New with
  the user's approval: `com.apple.Safari.SafeBrowsing.Service` in the sandbox's mach-lookup exception.
  macOS 27.2.1, Apple Silicon.
- Method: unit tests; command-line probes with the same WebKit API, with and without the sandbox; the running app
  driven in the background, with full-screen control only to choose a file in the system Open panel.

## Unit tests

37 tests pass. New: the Reading List adds, marks read, de-duplicates, refuses an edit that takes another entry's
address, imports and persists; the bookmarks parser keeps Safari's Reading List apart instead of skipping it; Safari
history JSON (schema 1) keeps visited web pages and refuses other schema versions; Chrome's history export; a Safari
export ZIP made by `/usr/bin/zip` (deflated) yields its history, bookmarks and Reading List and ignores the passwords
file; history import skips duplicates and visits older than the retention period.

## Dangerous-site warnings

| Check | Result |
| --- | --- |
| Probe without sandbox, Google's test phishing page | WebKit shows `_WKWarningView` |
| Probe with Saker's entitlements | No warning; the page loads. Log: `deny mach-lookup com.apple.Safari.SafeBrowsing.Service` |
| Probe with the lookup exception | Log: "beginSafeBrowsingCheck: threat found … type=phishing … showing warning"; `_WKWarningView` shown |
| Saker, `https://testsafebrowsing.appspot.com/s/phishing.html` | "Deceptive Website Warning" with Show Details and Go Back |
| Settings › Privacy & Security | "Warn about dangerous websites", on by default; applies to new tabs. Turning it off was not tested |

## Reading List

| Check | Result |
| --- | --- |
| Bookmarks › Add to Reading List on two tabs | Both listed as Unread with title, address and date |
| Open | Opened the page and marked it Read; the Read filter shows it; the button changes to Mark Unread |
| Edit | Sheet with Name and Website address; saving a name works. The invalid-address message was not shown on screen (covered by the store test's checks) |
| Delete with confirmation | Not tested on screen |

## Import Browsing Data

| Check | Result |
| --- | --- |
| File › Import Browsing Data… with an invented Safari export ZIP (History.json, Bookmarks.html with a Reading List folder) | "Imported 1 bookmark. 1 added to Reading List. Imported 2 history visits."; the records are in history.json, bookmarks.json and readingList.json, the Reading List entry with source "Safari export" |
| A real Safari export | Not verified: Safari's own export was not made, as it holds real browsing data. The format follows Windows' provisional schema-1 reader |

## Also checked

- Session restore after relaunch: four tabs saved and restored.
