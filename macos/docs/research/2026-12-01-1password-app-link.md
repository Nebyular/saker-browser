# Linking 1Password's extension to the 1Password app

- Date: 2026-12-01. macOS 27.2.1, Apple Silicon; 1Password for Safari 8.12.42; 1Password 8 app installed.
- Question: can Saker give 1Password's extension the link to the 1Password app (Touch ID unlock, unlocking with the
  app), as Safari does?
- Method: reading the installed bundles' Info.plists, entitlements and strings; small probes in the scratchpad (not
  in the project).

## How Safari does it

1Password's Safari extension sends `browser.runtime.sendNativeMessage("", …)` (`core` with `SweDeviceMessage`,
`Biometry`, `query-active-status`, …). Safari hands each message to the extension's own add-on
(`com.1password.safari.extension`, extension point `com.apple.Safari.web-extension`), whose
`SafariWebExtensionHandler` talks to the 1Password app through 1Password's app group.

## Finding 1: Saker cannot use the Safari route

Safari's Info.plist declares the `com.apple.Safari.web-extension` extension point with
`NSExtensionHostEntitlement = com.apple.private.can-load-any-content-blocker`. Only a process with that Apple-private
entitlement may load those add-ons; no third-party app can be signed with it. A probe confirmed it: PlugInKit lists the
add-on (`pluginkit -m -i com.1password.safari.extension`), but `NSExtension` returns nothing for an ordinary process,
by identifier or by extension point.

WKWebExtension's native-messaging delegate methods exist, but Saker would have nothing to forward the messages to.

## Finding 2: Windows' route works on the Mac, with conditions

Windows Saker runs 1Password's Firefox extension and talks to `1Password-BrowserSupport` (inside
`1Password.app/Contents/Library/LoginItems/1Password Browser Helper.app`) over standard input and output (Chromium and
Firefox native messaging). The same helper is on this Mac.

| Probe | Result |
| --- | --- |
| Unsandboxed, ad-hoc signed program starts the helper | It answers: `BrowserVerificationFailed`, `UnknownBrowser` |
| The same program inside the App Sandbox (as Saker is) | The helper starts but never answers |

The helper checks the code signature of the browser that started it. Its strings include "Client's code signature didn't
enforce the hardened runtime", `VerifiedCustomBrowser`, `BrowserSignatureInvalid` and `UnknownBrowser`.
1Password's documented route for other browsers is Settings › Browser › Add Browser. It accepts only a browser signed
for distribution, with the hardened runtime, installed in /Applications
(https://support.1password.com/additional-browsers/). Browsers known to work this way are not sandboxed; for example,
Orion's signature has no App Sandbox entitlement.

## Finding 3: an XPC helper gets past the sandbox

A probe app shaped like Saker was built in the scratchpad. The app is sandboxed, with the hardened runtime and ad-hoc
signing. It contains an XPC service with no App Sandbox entitlement, which starts 1Password's helper and relays what it
says. The helper answered through it exactly as it answers an unsandboxed program:
`BrowserVerificationFailed`, `UnknownBrowser`. So the sandbox is no longer the blocker; signing is.

Still unknown until Saker is signed with Developer ID: whether 1Password, after Add Browser, accepts a helper that an
XPC service started. 1Password looks at the "running application" that started its helper, and macOS treats an app's
XPC service as part of that app.

## What full integration would need

1. **Developer ID signing and notarisation.** This is blocked on the user's Apple Developer account. Ad-hoc builds are
   always "UnknownBrowser".
2. **A way out of the sandbox for the helper.** There are three choices, all needing the user's decision:
   - (a) A small unsandboxed helper of Saker's own (an XPC service) that starts 1Password's helper. Chosen by the user
     and shown to work past the sandbox (finding 3). It is the only unsandboxed part, and it only starts 1Password's
     signed helper and relays its messages.
   - (b) A sandbox exception for 1Password's services. This is unlikely to be enough, because the helper also runs in
     the sandbox it inherits.
   - (c) Turning off the App Sandbox, as Chrome, Firefox and Orion do. This weakens a security control.
3. **1Password's Chromium or Firefox extension loaded by Saker** (WKWebExtension can load an extension folder), plus
   Saker implementing native messaging: `connectNative`/`sendNativeMessage` relayed to the helper with the 4-byte
   length framing.
4. **The user adds Saker** in 1Password › Settings › Browser › Add Browser.

## Built (milestone 20)

Saker now installs Firefox packages and relays their native messaging through the XPC helper; with
1Password's Firefox package the host starts from inside Saker and answers `UnknownBrowser`
(test record 2026-12-01-m20-native-messaging.md). Only signing is left.

## Until then

1Password for Safari works in Saker on its own (it opened its welcome page). In its settings, turn off "Integrate
with 1Password app" and sign in in the extension: this gives filling and saving, but no Touch ID unlock or shared
unlock. Passkeys need Apple's web-browser public-key-credential entitlement, which also needs the Developer account.
