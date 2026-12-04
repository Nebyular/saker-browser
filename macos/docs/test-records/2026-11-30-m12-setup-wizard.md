# Milestone 12 test record: first-launch setup ("Make Saker yours")

- Date: 2026-11-30
- Build: branch `m12-setup-wizard`, built with `swiftc` from the Command Line Tools, ad-hoc signed. No new
  entitlements. macOS 27.2.1, Apple Silicon.
- Model: Windows' eight-step setup (`windows/fluent/FirstLaunchSetupUI.cs`, `FirstLaunchSetupCatalog.cs`).
- Method: unit tests; the running app driven in the background (in two sittings: Saker's window was briefly on
  another Space behind a full-screen app, where background clicks do not reach it).

## Unit tests

32 tests pass; new: setup resumes at its saved step, older settings files without a step start at 0, and a negative
step is treated as 0.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| Menu | Saker › Set Up Saker… opens setup over the window, at step 1 when setup was finished | Pass |
| Step 1, Bring your data | Explains exporting from Safari, Chrome, Edge and Firefox; Import Bookmarks… button (same import code as the Bookmarks window, tested in milestone 7) | Pass (import not repeated) |
| Step 2, Search | Search provider picker with the current choice (DuckDuckGo) | Pass |
| Step 3, Passwords | Installed "1Password" (from 1Password for Safari) is offered with its on/off switch; Bitwarden and Proton Pass for Safari listed under "From the App Store" | Pass |
| Resume | With the saved step set to Passwords and setup not finished, Saker opened setup by itself at "Step 3 of 7: Passwords" on launch | Pass |
| App Store pages | `macappstore://apps.apple.com/app/id…` opens the app's page (checked with uBlock Origin Lite's ID); every catalogue ID matches its app in Apple's lookup service | Pass |
| | Search addresses (`…/search?term=`) did not navigate the App Store, so setup links to specific apps only | Noted |
| | "View in App Store" for Bitwarden opened Bitwarden's page in the App Store | Pass |
| Step 4, Ad blocking | uBlock Origin Lite (on) with its private-window switch, website access and Options…; Ghostery under "From the App Store" | Pass |
| Step 5, Useful extensions | No Youtube Shorts and Userscripts offered; SponsorBlock and Dark Reader suggested. Turning No Youtube Shorts on showed its review ("Turn on …?", storage, `*://*.youtube.com/*`), then it turned on and its toolbar button appeared | Pass |
| | Its "Allow in private windows" came back on: the choice from an earlier test of that extension is kept | Noted |
| Step 6, Startup | Restore previous tabs and windows switch | Pass |
| Finish later | Closed setup and saved `setupStep: 5`; Saker › Set Up Saker… reopened at "Step 6 of 7: Startup" | Pass |
| Step 7, Ready | Summary: Search DuckDuckGo, Startup Restore previous tabs, Extensions No Youtube Shorts Extension and uBlock Origin Lite Extension; only Back and Start browsing | Pass |
| Start browsing | Closed setup; settings show `setupDone: true`, `setupStep: 0` | Pass |

## Not built, by design

- No profile step (macOS has no named profiles yet), no PDF or download-folder step (PDFs open in the tab; downloads
  go to Downloads). Recorded as differences.
- AdGuard, 1Blocker and Wipr are left out of suggestions: they are Safari content blockers, which Saker cannot run.
