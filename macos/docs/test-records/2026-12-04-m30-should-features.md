# Milestone 30 test record: downloads' source, website notifications, saved addresses, feedback, omnibox suggestions

- Date: 2026-12-04
- Build: branch `m30-should-features`, Debug, built with Xcode. macOS 27.2.1, Apple Silicon.
- Method: unit tests (82 pass, 6 new), the platform checks, and the running app under full control.

## Results

| Area | Check | Result |
| --- | --- | --- |
| Downloads | A file Saker creates is already quarantined by macOS (LSQuarantineTypeSandboxed, agent Saker), so Gatekeeper checks downloads; rewriting the quarantine properties dropped that type, so Saker does not touch them | Finding (unit test keeps it) |
| | Finished downloads record their source and page in Finder's "Where from" (com.apple.metadata:kMDItemWhereFroms); only http(s) addresses without credentials | Pass (unit test) |
| Website notifications | The system WebKit gives pages `Notification` (permission "default") but no public way for Saker to grant or show; Saker's page script stands in | Finding |
| | Notification.requestPermission() after a click shows "Allow notifications from 127.0.0.1?" (Not now default); Allow answers "granted" and is listed in Settings › Websites; Remove clears it | Pass |
| | new Notification(…) fires "show"; macOS showed the banner (checked by the user); clicking it brought Saker forward and the page got "click" | Pass |
| | Permission reads "default" for a moment after a page loads, then the remembered answer | Limitation |
| | On this development Mac, clicking the banner also started the copy in /Applications (same bundle identifier) | Note |
| Saved addresses | Settings › Autofill: Add Address… saved "Jane Tester, 1 Test Street"; listed with Edit and Remove | Pass |
| | Edit › Fill Address › Jane Tester on a test form filled 8 fields (given and family name, email, phone, street, city, postcode and the Country menu) and said so | Pass |
| | Unit tests: vCard 3.0 and 4.0 (folded lines, item groups, ADR with two street lines); the file is AES-GCM sealed with a key in the login keychain, the email is not in it, and without the key it is reported and left as it is | Pass |
| Feedback | Help › Send Feedback…: type, title, description, "Included: what you write, Saker 0.1.0 (1), macOS 27.2.1, arm64", picture of the current page with preview and Remove | Pass |
| | Open as GitHub Issue opened GitHub's new-issue page with the report (GitHub asked to sign in first, as it does when not signed in); nothing was submitted | Pass |
| Omnibox suggestions | Typing "uic hello" shows the add-on's default suggestion and its own ("hello world, from the add-on", markup removed); choosing it sent "hello world" to the add-on, which opened its page | Pass |
| Passkey entitlement | Request steps and text in `docs/passkey-entitlement.md`; the request is the Account Holder's | Prepared |

## Not verified

- Save Report… writing files (the automation cannot choose a folder in save panels).
- Importing a real vCard exported from Contacts.
- Notifications from service workers (registration.showNotification) and push; tags replacing a notification.
