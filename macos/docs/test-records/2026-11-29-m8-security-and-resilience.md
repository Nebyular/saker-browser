# Milestone 8 test record: security and resilience

- Date: 2026-11-29
- Build: branch `m8-security-and-resilience`, built with `swiftc` from the Command Line Tools, ad-hoc signed.
  `Saker-Info.plist` now has `NSAppTransportSecurity › NSAllowsArbitraryLoadsInWebContent` (approved by the user).
  macOS 27.2.1, Apple Silicon.
- Method: unit tests; the running app driven with real input against public test sites (badssl.com, neverssl.com,
  example.com) and a local server; the session file and log stream; a forced kill (`kill -9`) for crash recovery;
  counting WebKit content processes.

## Unit tests

29 tests pass; new `HTTPSUpgradeTests`: http pages are tried over https (port 80 dropped, other ports kept); https,
localhost, `*.localhost`, loopback addresses and `.local` hosts are left alone.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| HTTP sites | Before the ATS exception, every non-local http page failed with "App Transport Security policy requires the use of a secure connection" | Found and fixed |
| HTTPS-only mode | Off by default; with it on, `http://example.com` opened as `https://example.com/` | Pass |
| | `http://neverssl.com` (no HTTPS; its https page sends visitors back to http): "Secure connection not available … sends HTTPS visitors back to HTTP" with Continue to HTTP Site | Pass |
| | Continue to HTTP Site opened the http page (open padlock); the choice lasts until Saker quits | Pass |
| Certificate errors | `https://expired.badssl.com`: "This connection is not private — expired.badssl.com’s certificate is not trusted…" with Try Again only (no bypass) | Pass |
| Mixed content | `https://mixed-script.badssl.com`: the insecure script did not run (the page stays grey instead of turning red) | Pass |
| | `https://mixed.badssl.com`: the insecure image shows and the padlock reports a secure connection, which fits WebKit upgrading insecure images to HTTPS (not confirmed at the network level) | Pass (inferred) |
| Session recovery | After `kill -9`, relaunching restored both windows (7 and 4 tabs) from the continuously saved session | Pass |
| Sleeping tabs | Sleep Tab on a background tab: one WebKit content process ended; the tab shows a moon and dims | Pass (after fix) |
| | Selecting the sleeping tab loads its page again | Pass |
| | Automatic: with the period set to 1 minute, a background tab was put to sleep about a minute after it was left; the selected tab and already-sleeping tabs were left alone | Pass |
| | Sleep Tab is unavailable for the selected tab and for tabs already asleep (restored, not yet shown) | Pass |
| Spellcheck | Off at first (no underlines); with `WebContinuousSpellCheckingEnabled` on by default, typing "teh quik" in a page text field was corrected to "The quick" | Pass (after fix) |

## Fixed during testing

- Non-local http sites never loaded (App Transport Security); web content is now exempt, with the user's approval.
- The sleeping state was not observed, so the moon icon did not appear until something else redrew the tab.
- Spellchecking in web text fields was off; it is now on by default, with Edit › Spelling and Grammar.

## Not tested

- The Dock menu (New Window, New Private Window): the test tools may not click the Dock.
- HSTS; HTTPS-only fallback for a site whose https simply fails to connect (rather than redirecting back).
- Sleeping a tab that plays media (it should stay awake).
- Building, running or testing from Xcode.
