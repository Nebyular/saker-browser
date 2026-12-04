# Milestone 27 test record: must checks and Firefox add-on compatibility

- Date: 2026-12-04
- Build: branch `m27-must-checks`, Debug, built with Xcode. macOS 27.2.1 (system WebKit 22625.2.8.11.9), Apple Silicon.
- Method: unit tests (72 pass), two new opt-in tests (`ExtensionAPISurfaceTests`, `WebPlatformChecksTests`), and the
  running app.

## Firefox add-on compatibility

Full report: `docs/extension-compatibility.md`.

| Check | Result |
| --- | --- |
| API surface (probe extension with every permission, MV2 and MV3) | 19 namespaces: alarms, browserAction/action, pageAction, commands, contextMenus/menus, cookies, declarativeNetRequest, dom, extension, i18n, permissions, runtime, scripting, storage, tabs, webNavigation, webRequest, windows. 22 permissions unrecognised (history, bookmarks, downloads, proxy, privacy, identity, theme, webRequestBlocking and more). No sidebar, devtools or omnibox even when declared |
| Blocking webRequest | A listener with `"blocking"` is accepted without error; ClearURLs installed in Saker did not remove `utm_source`, `utm_medium` or `fbclid` |
| Top 50 add-ons on addons.mozilla.org | Downloaded, SHA-256 checked, read (not run); 31 ask for blocking webRequest; most common missing: management, downloads (without native messaging), privacy, browsingData, offscreen, sidePanel, getBrowserInfo |
| Saker's additions | `runtime.getBrowserInfo` (Saker's name and version), `management.getSelf`, `storage.managed` (empty) and `contentScripts.register` (through scripting) answer in a Saker-prepared package (probe 4) | Pass |
| | `browserAction.setBadgeTextColor` is still missing on `browser` (WebKit's object keeps no added members) | Not fixed |
| Dark Reader 4.9.136 via Add to Saker | Installed, turned a white page dark; removed afterwards | Pass |
| ClearURLs 1.28.0 via Add to Saker | Installed, button shown, tracking parameters stayed; removed afterwards | Expected gap |

## Web platform (`WebPlatformChecksTests` with `tools/platform-checks/serve.sh`)

Media made by ffmpeg (320×240 test pattern, 440 Hz tone, 3 s), played muted in Saker's tab settings; video counts as
decoded when a frame drawn to a canvas has many colours (WebKit reported 0 frames for VP9 in
`getVideoPlaybackQuality`, but its pictures are decoded).

| Check | Result |
| --- | --- |
| canPlayType | H.264, VP9, AAC, Opus, HEVC "probably"; AV1 "" (not supported) |
| H.264 High + AAC (MP4) | Plays past 1 s, 207 colours | Pass |
| VP9 + Opus (WebM) | Plays past 1 s, 215 colours | Pass |
| AAC (M4A), Opus (WebM) | Play past 1 s | Pass |
| Media Source, fragmented MP4 H.264/AAC | ManagedMediaSource, 3.08 s buffered, plays, 207 colours | Pass |
| Media Source, WebM VP9/Opus | ManagedMediaSource, 3.01 s buffered, plays, 223 colours | Pass |
| WebRTC loopback | Two RTCPeerConnections: canvas video sent as H.264, 10 frames decoded; data channel delivered "hello" | Pass |
| Service worker | Installs, activates, controls a page in its scope, answers `/sw/hello` itself and serves `/sw/offline-only` (404 on the server) from its cache; in a website data store of its own, deleted afterwards | Pass |
| WebAuthn | `PublicKeyCredential` present; `isUserVerifyingPlatformAuthenticatorAvailable()` false: no Touch ID passkeys without Apple's web-browser passkey entitlement | Gap |

## Other checks

| Area | Check | Result |
| --- | --- | --- |
| PDF files | A PDF opened with Saker (`open -a`) shows in a tab | Pass |
| | The tab was titled "New Tab"; local files without a title now show their file name ("saker-pdf-check.pdf") | Fixed |
| Edge import | File › Import from Chrome or Edge… on this Mac's real Edge `Default` profile offered Bookmarks (11) and History (24 visits), no search engine; cancelled, nothing imported | Pass |
| Print | ⌘P on a page shows the print panel with a preview and the PDF menu; choosing PDF opened the save sheet | Pass |
| | Saving the PDF: not done (the automation could not choose a folder in the save sheet; the printer was offline) | Not verified |

## Not verified (needs you or a release)

- A real Safari export (File › Export Browsing Data) imported.
- Listening with VoiceOver; walking the Tab order with Full Keyboard Access; Increase Contrast switched on.
- A Chinese, Japanese or Korean input method in the address bar and pages.
- Captions following a changed style in System Settings; Low Power Mode switched on.
- Granting the camera and microphone to a site; a call between two machines.
- Make Saker the Default Browser (changes your default browser).
- Bitwarden and Proton Pass.
- Updates against a published release.
