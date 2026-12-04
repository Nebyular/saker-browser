# Milestone 10 test record: Safari web extensions

- Date: 2026-11-30
- Build: branch `m10-safari-extensions`, built with `swiftc` from the Command Line Tools, ad-hoc signed with the
  approved entitlements (no new ones). macOS 27.2.1, Apple Silicon.
- Extensions installed from the App Store on this Mac: 1Password for Safari, No Youtube Shorts, uBlock Origin Lite,
  Userscripts.
- Method: the running app driven in the background; small command-line probes using the same WebKit API
  (`WKWebExtensionController`) to separate Saker's behaviour from WebKit's and the extensions' own.

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| Discovery | Settings › Extensions lists all four Safari web extensions; the sandbox allows the scan | Pass |
| Turning on | uBlock Origin Lite: review lists activeTab, alarms, declarativeNetRequest, declarativeNetRequestWithHostAccess, scripting, storage, unlimitedStorage, and "all websites". No Youtube Shorts: storage and `*://*.youtube.com/*` | Pass |
| | After Turn On: "Allow in private windows" (off by default), website access and Options… appear | Pass |
| | Turned-on extensions load again after a restart | Pass |
| Blocking rules | uBlock on edition.cnn.com: 37–39 requests blocked on a new tab (badge text read from WebKit) | Pass |
| | The tab restored at launch is filtered too (it waits for the extension) and its badge shows | Pass |
| | uBlock does not filter local pages (127.0.0.1), in Saker and in a plain WebKit probe alike: this is uBlock's choice | Expected |
| | A one-rule test extension blocked its target in every load order (web view before or after the extension) | Pass (probe) |
| Toolbar | uBlock's icon in every window; its popup shows the site and filtering mode; badge redraws | Pass |
| | A private window shows only extensions allowed in private windows | Pass |
| | Turning an extension off removes its button | Pass |
| Options | Options… opens uBlock's dashboard (`webkit-extension://…/dashboard.html`) in a tab | Pass |
| Content scripts | No Youtube Shorts hides the Shorts sidebar link and shelf on youtube.com | Pass |
| | In a private window with "Allow in private windows" on | Not verified: the page did not paint in background screenshots |
| | After turning it off, Shorts return on reload | Not verified: same reason |
| Native messaging | 1Password's extension cannot reach its app | Not available (see `differences`) |

## Fixed during testing

- Pages restored at launch loaded before extensions and their blocking rules were ready; they now wait (up to 10 s).
- Toolbar badges did not redraw when WebKit updated an action.
- Extension options pages were cancelled as "links for other apps"; `webkit-extension:` is now internal and opens only
  in tabs an extension opened for it, never from an ordinary page.
- Content scripts did not run: only `requestedPermissionMatchPatterns` were granted. Saker now grants
  `allRequestedMatchPatterns`, which include content-script sites and are what the review shows.
- Private windows showed buttons for extensions not allowed there.

## Not tested

Userscripts; extension popups beyond uBlock's; permission prompts for optional access; tabs and windows APIs from an
extension's side; Xcode build.
