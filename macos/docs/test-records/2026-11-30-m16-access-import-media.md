# Milestone 16 test record: keyboard and VoiceOver, Chrome/Edge import, Now Playing

- Date: 2026-11-30
- Build: branch `m16-access-import-media`, built with `swiftc` from the Command Line Tools, ad-hoc signed. No new
  entitlements or private API in Saker. macOS 27.2.1, Apple Silicon.
- Method: unit tests; a scratch-only auditor linked into the test build (not in the project) in which Saker writes its
  own accessibility tree to a file every 10 seconds; command-line probes with the same WebKit API; the running app,
  with full-screen control only for the system Open panel.

## Unit tests

43 tests pass. New: Chrome bookmarks JSON (folders joined with " / ", non-web links skipped, a damaged file refused);
a History database built with SQLite in the test (visits read and converted from Chromium time, a file:// visit
skipped, the browser folder resolving to its Default profile, a non-profile folder refused); the search engine taken
only when exactly a built-in provider (DuckDuckGo and Google accepted; a changed Bing URL and a policy-managed engine
refused; no stored choice gives none).

## Keyboard and VoiceOver

| Area | Finding | Result |
| --- | --- | --- |
| Main window toolbar and tabs | All controls named; tabs carry Sleeping/Muted/Playing sound in their names and Mute Tab and Close Tab actions | Pass |
| Toolbar controls with no menu route | Downloads, connection information, tab search and extension buttons | Fixed: View › Show Downloads (⌥⌘L), Connection Information, Search Tabs… (⇧⌘A), Extensions › each extension; all four opened from the menu (uBlock's popup appeared as "uBlock Origin Lite") |
| Settings: General, Privacy & Security, Advanced | Controls named through their labels | Pass |
| Settings › Websites | Every button was just "Remove" | Fixed: "Remove data stored by cnn.com", "Remove camera answer for …" |
| Settings › Extensions (and setup) | "Allow in private windows" and "Options…" did not say which extension | Fixed: "Allow uBlock Origin Lite Extension in private windows", "uBlock Origin Lite Extension options" |
| Profiles window | Both name fields unnamed | Fixed: "Current profile name", "New profile name" |
| Tab search field | Unnamed | Fixed: "Search tabs" |
| Setup | Name field unnamed; title not a heading; step changes silent; Escape did nothing | Fixed: "Profile name", heading, step announced, Escape = Finish later |
| Address suggestions | Arrowing through them was silent (focus stays in the field) | Fixed: the highlighted suggestion is announced |
| History, Bookmarks, Reading List, Clear Browsing Data | Named (search fields use the system search field and its placeholder) | Pass |
| Listening with VoiceOver; Tab order with Full Keyboard Access | | Not done |

## Import from Chrome or Edge

| Check | Result |
| --- | --- |
| File › Import from Chrome or Edge… | Opens at ~/Library/Application Support/Google/Chrome |
| This Mac's real Chrome "Default" profile | Review showed Bookmarks (0), History (47 visits), Search engine (none to import); cancelled, nothing imported |
| An invented profile (Bookmarks, History, Preferences with DuckDuckGo) | Review showed Bookmarks (1), History (2 visits), Search engine (DuckDuckGo); with the search engine unticked (to keep the profile's own Bing setting), "Imported 1 bookmark. Imported 2 history visits." |
| A real Edge profile | Not tried |

## Now Playing and media keys

| Check | Result |
| --- | --- |
| Probe, inside Saker's sandbox, playing a near-silent clip | WebKit reports the page as active Now Playing, the app registered as the Now Playing application, with the page title and duration; the Media Session API is on |
| Probe: a MediaRemote pause command while the probe was Now Playing | The page paused |
| Probe: web view removed from its window (as when switching tabs) | Still Now Playing and still playing |
| Saker: clip playing in a background tab | Kept playing (counter at 1:58 after about two minutes; tab named "Playing sound") |
| Saker: a MediaRemote pause command | Did not pause Saker's clip; MediaRemote does not tell other apps which app is Now Playing on this macOS, so where it went is unknown (possibly another app's audio). Not repeated |
| Pressing the keyboard's play/pause key with Saker playing | Not checked; to be tried by hand |

No Saker code was needed: WebKit already integrates with Now Playing and the media keys.
