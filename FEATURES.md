# Features by platform

One list for both platforms, so they stay in step. Each feature is **shared** (both platforms should have it) or
**platform-specific**. Status: `done`, `partial`, `planned`, `n/a`.

Labels for issues and pull requests: `platform:windows`, `platform:macos`, `platform:both`.

| Feature | Scope | Windows | macOS | Notes |
| --- | --- | --- | --- | --- |
| Tabs, history, bookmarks, downloads | shared | done | planned | |
| Browser data import (Chrome, Edge, Brave) | shared | partial | planned | |
| Password manager integration (1Password) | shared | partial | planned | |
| Firefox-style extensions (WebExtensions) | Windows | partial | n/a | About 11 of 51 API namespaces supported, 19 partial. MV2 extension pages; MV3 extension pages not yet. |
| Safari web extensions | macOS | n/a | planned | Through the system WebKit's web-extension support. |
| Verified extension reads (tamper check at use) | Windows | done | n/a | |
| Self-update with Release and Development channels | shared | partial | planned | Windows: signed GitHub-release updater built; first signed release and a real upgrade not yet done. |
