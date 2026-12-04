# Milestone 21 test record: extension services (idle, notifications, downloads) and Get 1Password

- Date: 2026-12-02
- Build: branch `m21-extension-services`, Xcode 27.2 archive exported for Developer ID (Jack Ford, S22LNATS7C),
  installed in /Applications; not notarised. No new entitlements. macOS 27.2.1, Apple Silicon.
- What it adds: Saker answers the stand-in script over its own native messaging channel
  (`io.github.nebyular.saker.extension`) with `idle`, `notifications` and `downloads`, which the system WebKit lacks;
  Settings › Extensions › Get 1Password / Update 1Password.
- Test extension: "Saker services test" (`saker-services-test@example.org`), added from a file; its button queries
  idle state, creates a notification with two buttons, and downloads a text file built as a `blob:` address.

## Unit tests

51 pass in Xcode (`xcodebuild test`). The stand-in test now also checks the script reaches Saker's channel and
provides `notifications.create`.

## Checks

| Check | Result |
| --- | --- |
| Idle, with 1Password | Saker sent "idle" after a minute without input and "active" when the user returned |
| Idle, test extension | `idle.queryState` answered |
| Notifications, first use | macOS asked whether Saker may send notifications; the user allowed it |
| Notification shown | macOS presented it (usernoted log: "Presenting", no Focus suppression) with its two buttons; with the banner style the user missed it, with the Alerts style it stayed |
| Notification button | The user pressed a button; the second notification ("You pressed button … on hello") appeared, so clicks reach the extension |
| Download (`blob:`) | `saker-services-test.txt` saved to Downloads with the extension's text; a second run made `saker-services-test (1).txt` |
| Update 1Password… (already installed) | Reached addons.mozilla.org and said "1Password is up to date. Version 8.12.46.29 is installed." |

## Not verified

- Get 1Password on a Mac without it (download, checksum, identifier check and review), and an actual update.
- 1Password locking itself on the "locked" or "idle" events (the events were sent; its response was not watched).
- Downloads from `http(s)` addresses and `saveAs`; 1Password's own attachments.
- Notification `onClosed` (dismissal).
