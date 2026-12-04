# Feature list checks (2026-12-03)

Checks behind the feature list updates of this date. macOS 27.2.1, M2 Pro. A command-line probe used the same system
WebKit (`WKWebView`) as Saker, outside Saker's sandbox.

| Feature | Check | Result |
| --- | --- | --- |
| HTTP/3 | `performance.getEntriesByType('navigation')[0].nextHopProtocol` after loading google.com and cloudflare.com | `h3` for both |
| HTTP/2 | The same on ipv6.google.com | `h2` |
| IPv6 | ipv6.google.com (IPv6-only address) | Loaded, on this Mac's network |
| HSTS | `http://web.dev/` (a `.dev` address, on the HSTS preload list) | Ended at `https://web.dev/` (the server may also have redirected) |
| Page sandbox | WebKit's page process (`com.apple.WebKit.WebContent.xpc`) | WebKit starts it in its own sandbox (Info.plist enables `BlockIOKitInWebContentSandbox`); Saker itself runs in the App Sandbox |
| Hardware video decoding | `VTIsHardwareDecodeSupported` | H.264 and HEVC: yes; AV1 and VP9: no (this chip has no decoder for them) |
| Minimum macOS | The release build | `LSMinimumSystemVersion` 27.0; arm64 only |
