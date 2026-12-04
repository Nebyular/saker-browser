# Milestone 11 test record: picture in picture, app icon and About

- Date: 2026-11-30
- Build: branch `m11-pip-and-branding`, built with `swiftc` from the Command Line Tools, ad-hoc signed. New with the
  user's approval: WebKit's private `_allowsPictureInPictureMediaPlayback` preference (set only when present) and the
  sandbox exception `com.apple.security.temporary-exception.mach-lookup.global-name` = `com.apple.PIPAgent`.
  macOS 27.2.1, Apple Silicon.
- Method: a local page with a 640×360 H.264 test clip and buttons for `requestPictureInPicture()`,
  `exitPictureInPicture()` and a delayed exit; command-line probes with the same WebKit API, with and without the
  sandbox; the running app driven in the background.

## Findings that shaped the change

| Check | Result |
| --- | --- |
| Plain `WKWebView` on macOS: `webkitSupportsPresentationMode('picture-in-picture')` | false: the public `allowsPictureInPictureMediaPlayback` is iOS only |
| With the private preference | true; enter and leave events and promises work |
| The same inside the App Sandbox | The floating window opens black and never starts; the log shows `deny mach-lookup com.apple.PIPAgent` |
| With the PIPAgent lookup exception | Works again |

## Manual checks in Saker

| Feature | Check | Result |
| --- | --- | --- |
| Picture in picture | The page's button opens the system player (`PIPPanel`); the page gets `enterpictureinpicture` and shows "This video is playing in picture in picture" | Pass |
| | Switched to another tab, then the page left picture in picture with the video still playing: Saker selected the video's tab again and the video kept playing | Pass |
| | The player's own return and close buttons | Not clicked: the system window does not appear in screenshots |
| | A tab with a video in picture in picture never sleeps | Not exercised (needs the 60-minute sleep timer) |
| App icon | macOS shows the orange falcon in its standard rounded shape, with the whole falcon inside | Pass |
| About | Saker › About Saker shows the detailed falcon artwork, name and version | Pass |

## Notes

- The app icon is made from the supplied 2048-pixel icon: drawn 12% larger on a square filled with its own gradient
  (sampled at its four corners), so macOS can apply its own mask (`tools/branding/make-macos-icon.swift`).
- Leaving picture in picture while the video still plays is treated as "back to tab". A page can also cause that by
  leaving picture in picture itself, but only after the user started it.
- Also seen in the sandbox log, not addressed here: `deny mach-lookup com.apple.Safari.SafeBrowsing.Service`.
  Safe Browsing may not work for WebKit in a sandboxed app.
- Xcode build (asset catalog compile) not verified; the scratch build uses an `.icns` made from the same images.
