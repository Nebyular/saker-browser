# Milestone 7 test record: system WebKit capabilities, autoplay, PDF, bookmark files

- Date: 2026-11-29
- Build: branch `m7-capabilities-and-portability`, built with `swiftc` from the Command Line Tools, ad-hoc signed.
  macOS 27.2.1, Apple Silicon.
- Method: a capability page served from `http://127.0.0.1:8767` with a cross-site iframe from `http://localhost:8766`
  (a different site), opened in Saker with `open -a`; results read from the page. Each line below is what the page
  measured, not an assumption about WebKit.

## Measured in Saker

| Capability | Result | Kind of evidence |
| --- | --- | --- |
| H.264, HEVC, VP9, AAC, Opus | `canPlayType` "probably"; Media Source `isTypeSupported` true | Reported support; playback not tested |
| AV1 | `canPlayType` "", MSE false | Not available on this Mac |
| MediaSource / ManagedMediaSource | present | API present |
| EME FairPlay (`com.apple.fps`) | key system access granted | Access granted; protected playback not tested |
| EME Widevine | NotSupportedError | Not available |
| WebGL, WebGL2 | contexts created | Functional |
| WebGPU | adapter obtained | Adapter only |
| Web Audio | AudioContext running at a real sample rate | Functional |
| Dedicated worker | computed 6×7 = 42 | Functional |
| Service worker | registered (`/sw.js`), activating | Registration only |
| Origin private file system | wrote and read back "saker" | Functional |
| Storage | quota estimate ≈ 19,661 MB; `persist()` false | Measured |
| Clipboard, Gamepad, WebAuthn, Geolocation, WebRTC, Notification | API present | API present only |
| Push API | absent | Not available |
| getUserMedia, getDisplayMedia | absent | Needs camera/microphone/screen entitlements and prompts (not added) |
| Global Privacy Control | `navigator.globalPrivacyControl` undefined | Not available |
| Colour emoji | 👩‍💻 measures 32 px at 32 px, drawn in colour | Functional |
| Third-party cookies | a cross-site iframe could not set or read a `SameSite=None` cookie | Functional (blocked) |
| Storage partitioning | the iframe's localStorage was not visible when the same site was opened at top level | Functional (partitioned) |
| PDF | an application/pdf page shows in WebKit's PDF view with zoom and download controls | Functional |

## Saker features

| Feature | Check | Result |
| --- | --- | --- |
| Autoplay | With the default setting, `audio.play()` without a click: sound blocked (NotAllowedError), muted played | Pass |
| Bookmark import | Bookmarks › Import… with a Chrome-format export: "Imported 2 bookmarks. 1 skipped"; folders "Bookmarks bar" and "Bookmarks bar / Reading"; the javascript: link skipped | Pass |
| Bookmark export | Export… wrote a standard bookmark file with nested folders; "Exported 3 bookmarks" | Pass |
| Tab strip | Selecting the last tab of an overflowing strip (⌘1 then ⌘9) scrolls it into view | Pass |
| Bookmark files | 4 unit tests: Chrome-style file with nested folders and entities; non-web links and Safari Reading List skipped; export round-trips; limits; duplicates | Pass |

## Not tested

- Importing real exports from Edge, Firefox and Safari (only a Chrome-format file was used).
- The autoplay setting turned off; PDF files sent from other apps.
- Real media playback for each codec, protected FairPlay playback, HTTP/2 and HTTP/3 (the test server is HTTP/1.1).
