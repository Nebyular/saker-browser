# Milestone 20 test record: native messaging for Firefox packages (1Password)

- Date: 2026-12-01
- Build: branch `m20-native-messaging`, unoptimised scratch build with `swiftc` from the Command Line Tools, ad-hoc
  signed, hardened runtime. Saker keeps its entitlements; the new `SakerNativeMessaging.xpc` has none, so it runs
  outside the App Sandbox (approved by the user). macOS 27.2.1, Apple Silicon. Xcode build not verified (not
  installed).
- Extension: 1Password's Firefox package 8.12.46.29 from addons.mozilla.org (SHA-256 matches the listing),
  `{d634138d-c276-4fc8-924b-40a0ea21d284}`. 1Password 8 app installed. Background: research note
  `docs/research/2026-12-01-1password-app-link.md`.

## Unit tests

50 tests pass. New: native messaging frames (round trip, a message split across reads, the size limit); host names
(Chromium and Firefox rules); package install (Firefox identifier read, `META-INF` left out, the stand-in script added
first to background scripts and pages, only the APIs the extension uses listed); unsafe names in a package refused
with nothing left behind.

## Checks

| Check | Result |
| --- | --- |
| WebKit loads the package (probe) | Loads with no manifest errors; MV2, persistent background page |
| Background script without stand-ins (probe) | Stops at start-up: `chrome.notifications` is missing, then `webNavigation.onCreatedNavigationTarget` |
| Stand-ins added to members (probe) | No effect: WebKit returns a fresh API object on each access |
| Stand-ins as a wrapper around `chrome` and `browser` (probe) | The background runs and calls `connectNative("com.1password.1password")` with `NmRequestAccounts` |
| Probe relaying to 1Password's host | Host answers `BrowserVerificationFailed` / `UnknownBrowser` (unsigned browser) |
| Saker › Settings › Extensions › Add from File… | The user picked the package; the review listed its permissions and all websites; turned on |
| Saker's helper (system log) | "Started host com.1password.1password for {d634138d-…}"; the host stopped with status 1 within 30 ms (its exit after `UnknownBrowser`); one retry 6 s later, then none for a minute |
| Safari version of 1Password in Saker | Turned off for this test, so the two do not clash |

## Signed with the user's Apple Development certificate

Optimised build, signed with "Apple Development" (team S22LNATS7C), hardened runtime, installed in
/Applications/Saker.app; the user added it in 1Password › Settings › Browser › Add Browser.

| Check | Result |
| --- | --- |
| Gatekeeper (`spctl --assess`) | Rejected, as expected for a development certificate; it runs locally |
| 1Password's answer (helper log) | `BrowserVerificationFailed` / `BrowserSignatureInvalid` (before Add Browser it was `UnknownBrowser`) |
| Helper signed with Saker's own code identity | Same answer |
| What 1Password checks (system log) | Its host asks LaunchServices for the process that started it (Saker's XPC helper) and validates that bundle's signature |
| 1Password's requirement (strings in its host) | `anchor apple generic` and a Mac App Store, Apple distribution or Developer ID leaf (`1.2.840.113635.100.6.1.13` under `6.2.6`), with the browser's team as `subject.OU`. Apple Development (`6.1.12`) is not accepted |

So the link needs a **Developer ID Application** certificate; this Mac's keychain has only Apple Development.

## Xcode (installed by the user)

| Check | Result |
| --- | --- |
| `xcodebuild` with Xcode 27.2, Debug, signing off | Builds; the helper is embedded at Contents/XPCServices/SakerNativeMessaging.xpc (bundle `io.github.nebyular.saker.NativeMessaging`, XPC service type Application); only the three known warnings |
| Release archive, automatic signing, team S22LNATS7C | Succeeds, signed "Apple Development" |
| Export for Developer ID (`-allowProvisioningUpdates`) | Fails: the team is "Jack Ford (Personal Team)", a free team, which cannot have Developer ID certificates |

## Toolbar button and 1Password's pages

The user reported that clicking 1Password's button did nothing.

| Check | Result |
| --- | --- |
| A minimal MV2 extension (background page, `browserAction.onClicked`, `runtime.sendMessage` from its own page), plain | Click opens its page; the page's message reaches the background and gets its reply |
| The same with Saker's stand-in script wrapping `browser` | No click event and no message delivery; wrapping only `chrome` works |
| Fix | The stand-in leaves WebKit's `browser` object in place (only adding the namespaces Saker stands in for) and wraps `chrome`; packages added earlier are prepared again when they load (script version 5) |
| 1Password in Saker after the fix | The welcome page works ("Welcome to 1Password!" and its setup steps); clicking the button from another tab returns to it |
| Before the fix | Its pages showed "Something went wrong" and, once, "needed to restart" (`db-term`): their messages to the background got no reply |

51 unit tests pass (new: a package from an older Saker is prepared again and loses the retired script).

## Sign in, keyboard shortcuts and system integration (2026-12-02)

| Check | Result |
| --- | --- |
| 1Password's "Sign in" (user report: did nothing) | It sets `window.location` to `https://start.1password.com/signin/?auth-only=1`; WebKit asks the navigation delegate, but a web view made for extension pages cannot show a website, so nothing happened. Fixed: Saker opens the site in an ordinary tab in the extension page's place; Sign in now reaches 1Password's sign-in page |
| Extension keyboard shortcuts | Added: `commands` work unless a Saker menu item uses the same keys (Chrome's rule). 1Password's ⌘. stays Saker's Stop; its ⇧⌘L (lock) is passed on. Not yet seen working: needs a signed-in 1Password |
| Extension items in the page context menu | Already supported (`menuItems(for:)`) |
| APIs 1Password uses that WebKit lacks (probe) | `idle`, `notifications`, `downloads`, `privacy`, `management`, `storage.managed`, `webNavigation.onCreatedNavigationTarget`, `commands.update`, `runtime.onSuspend`, `runtime.requestUpdateCheck`, `permissions.addHostAccessRequest`/`removeHostAccessRequest`, `browserAction.getUserSettings`, `devtools`; Saker's stand-ins do nothing, so locking on idle or when the Mac locks, notifications and attachment downloads do not work |
| System passkeys (local test page) | `http://127.0.0.1`: SecurityError (not a valid domain, as everywhere); `http://localhost`: platform authenticator reported, but `navigator.credentials.create` fails at once with NotAllowedError and no system sheet (needs Apple's web browser public-key credential entitlement) |
| System password AutoFill in pages | None shown on focusing a login field |

## Signed in to 1Password (2026-12-02, full-screen control)

Local test page `http://localhost:8767/login.html`, made-up test details only.

| Check | Result |
| --- | --- |
| 1Password's icon in the email field | Appears on focus; its menu said "No items to show" before saving |
| Save | After submitting test details, 1Password offered "Save login?" (localhost) and saved it ("Login saved") |
| Fill | On the empty page its menu listed the saved item; choosing it filled email and password |
| Passkey create | "Create a passkey": 1Password's own "Save passkey?" (Update Existing); saved; the page got the credential |
| Passkey use | "Sign in with a passkey": 1Password offered "Use passkey"; the page got the same credential |
| Lock with ⇧⌘L | The field's icon changed to a padlock (locked) |
| Page context menu in a text field | "1Password" appeared twice: WebKit adds extension items there itself. Fixed: Saker adds only items WebKit did not; now once. The system's AutoFill submenu (Contacts, Passwords, Credit Card) is there too |
| Signed in after restarting Saker | Lost: WebKit gave the extension a new `webkit-extension://` address each launch, and its IndexedDB database belongs to the address. Fixed: the address is now fixed from Saker's identifier for the extension; a probe confirmed storage.local, IndexedDB and 1Password's database survive a restart. 1Password's setup ticks still show in each new welcome tab (it keeps them in sessionStorage, by design) |
| After the fix, the user signed in again; Saker quit and reopened | Still signed in: no welcome page, and the toolbar popup asks only for the password to unlock (1Password locks on restart without its desktop app) |

## Developer ID (2026-12-02; the user joined the paid Apple Developer Program)

| Check | Result |
| --- | --- |
| Xcode archive and export for Developer ID (`-allowProvisioningUpdates`) | Signed "Developer ID Application: Jack Ford (S22LNATS7C)" through Apple's cloud-managed certificate; hardened runtime; Saker sandboxed, its helper not; `spctl`: "Unnotarized Developer ID" |
| 1Password, Saker re-added in Settings › Browser | Still `BrowserSignatureInvalid` while the helper was signed as `io.github.nebyular.saker.NativeMessaging` |
| Helper signed with Saker's own code identity (`OTHER_CODE_SIGN_FLAGS = --identifier io.github.nebyular.saker` on the helper target) | Accepted: no verification failure |
| Then the connection stalled for 10 s and the extension tried `com.1password.1password7` | The extension's first message never reached the host: Saker confirmed the connection only after the host had started, and WebKit does not deliver messages on a port whose connection is still pending (an `async` delegate made it worse). Fixed: the delegate attaches handlers and confirms at once, queues messages while the host starts, and disconnects the port with the reason if it cannot |
| After the fix (helper log, message types only) | `To host: NmRequestAccounts` then `From host: Success`: the extension and the 1Password app now talk |
| Touch ID unlock in the extension | Works (checked by the user): the extension unlocks through the 1Password app with Touch ID |

## Not verified

- 1Password accepting Saker: needs a Developer ID Application certificate (see above).
- Signing in to 1Password in the extension, filling and saving.
- Removing an extension added from a file (covered only by reading the code).
