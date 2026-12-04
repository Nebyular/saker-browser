# Requesting Apple's web browser passkey entitlement

Saker's pages get `PublicKeyCredential`, but macOS refuses Touch ID and iCloud Keychain passkeys to a web view unless
the app holds `com.apple.developer.web-browser.public-key-credential` (test record 2026-12-04-m27-must-checks.md).
Apple grants it per team, on request. Passkeys through 1Password's extension already work without it.

## What you do (team S22LNATS7C)

1. Make sure the team's App ID for `io.github.nebyular.saker` has the **Default Web Browser** capability (Saker
   already declares http/https and offers to become the default browser).
2. As the **Account Holder** (other roles reportedly get "Your account can't access this page"), open the
   entitlement request form from the entitlement's page in Apple's documentation, or from
   developer.apple.com/contact/request/, and ask for the **Web Browser Public Key Credential** entitlement for macOS.
3. Suggested request text:

   > Saker is a general-purpose web browser for macOS (io.github.nebyular.saker, team S22LNATS7C), built on WKWebView
   > and distributed as a notarised Developer ID app. It can be set as the default browser. We request the Web Browser
   > Public Key Credential entitlement so websites opened in Saker can register and use passkeys and security keys
   > through the system's WebAuthn support, as in Safari. Saker does not store or relay credentials itself.

4. Approval can take weeks. If it is shown as "issued" but the App ID still says "Submitted", follow up on the same
   support case.

## What Saker needs once Apple approves (your approval for the entitlement change)

- Add the entitlement to `Saker/Saker.entitlements` (CLAUDE.md: entitlements change only with your say), and record it
  in CLAUDE.md's approved list.
- A Developer ID provisioning profile for the App ID with the capability, embedded in the app
  (`Contents/embedded.provisionprofile`); restricted entitlements need one even outside the App Store.
- Check: `isUserVerifyingPlatformAuthenticatorAvailable()` returns true in the platform checks
  (`WebPlatformChecksTests`), then a passkey sign-in on a real site.

Background from Apple's developer forums (not official documentation):
https://developer.apple.com/forums/thread/829169, https://developer.apple.com/forums/thread/852550
