# Milestone 18 test record: extension refresh, session fix, measurements, privacy, contrast

- Dates: 2026-12-01 (extension refresh on branch `m17-extension-refresh`, merged; the rest on
  `m18-measure-privacy-access`).
- Builds: the everyday unoptimised scratch build, and an optimised (`-O`) build for measurements, both with `swiftc`
  from the Command Line Tools and ad-hoc signed. No new entitlements. macOS 27.2.1, Apple Silicon; the Command Line
  Tools SDK is macOS 26.4.

## Extensions installed while Saker runs

| Check | Result |
| --- | --- |
| SponsorBlock (installed from the App Store at 01:22) | Listed as "SponsorBlock for YouTube - Skip Sponsorships Extension"; Saker had only scanned at launch |
| A copy of an extension app placed in /Applications while Saker ran | Appeared in Settings › Extensions without a restart, and disappeared when removed |
| ~/Applications | The sandbox cannot read it (sandboxed probe); its search was removed. The App Store installs into /Applications |

## Session lost when the last window closed

Saker ran from 16:20 to 01:23 and reopened with only a new tab. Closing a window saved the session at once, so closing
the last one saved an empty session. New unit test (fails before the fix, passes after); in the app, three tabs, close
the window, quit, reopen: the three tabs came back.

## Measurements

Optimised build; local test pages; Saker plus every WebKit process it started (`footprint`); CPU over 60 s after 60 s idle.

| Measure | Result | Windows |
| --- | --- | --- |
| Startup, launch to first window on screen | median 0.45 s (five warm launches), 0.92 s first | about 1.1 s warm |
| 1 tab, extensions off | 137 MiB, 0.18% of a core | about 121 MiB |
| 1 tab, extensions on (uBlock Origin Lite, No Youtube Shorts, SponsorBlock) | 281 MiB, 0.02% | |
| 10 tabs, extensions off | 263 MiB, 0.78% | 322 MiB, 1.2% |
| 10 tabs, extensions on | 557 MiB, 0.32% | |
| Speedometer 3.1 (1200×800 window, extensions off) | 41.9 ± 4.4 | about 21.0 (Edge 28.0) |
| JetStream 3.0 | 318.84 | not measured |
| MotionMark 1.3.1 (full screen) | 8,971.89 at 60 fps ± 5.09% | not measured |

Extensions add about 150 MiB to Saker's own process (uBlock's compiled rules). A Safari comparison was not run.
The user's extension settings and session were backed up before the runs and restored afterwards.

## Privacy

| Check | Result |
| --- | --- |
| WebKit's Intelligent Tracking Prevention for Saker's data store | On (`_resourceLoadStatisticsEnabled` true) |
| Global Privacy Control, system WebKit default | Off: no Sec-GPC header, `navigator.globalPrivacyControl` undefined |
| With Saker's new setting (on by default) | A test page saw `Sec-GPC: 1`; a probe saw `navigator.globalPrivacyControl === true` |
| User agent before | ended at "(KHTML, like Gecko)": no browser version |
| User agent now | `… (KHTML, like Gecko) Version/27.2 Safari/605.1.15 Saker/0.1.0` (the test page showed it) |

`globalPrivacyControlEnabled` is on WKWebpagePreferences in the running WebKit but not declared in the 26.4 SDK; Saker
sets it by name when present.

## Accessibility

| Check | Result |
| --- | --- |
| Increase Contrast | Saker's own faint tints now strengthen and the selected tab gets an outline; not yet seen with the setting on |
| Chinese, Japanese or Korean input | Not tried: no such input method is enabled on this Mac |

## Tests

44 unit tests pass.
