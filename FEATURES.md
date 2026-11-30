<!-- Generated from features.yaml by tools/features/generate.py. Do not edit by hand. -->

# Features by platform

One list for both Saker platforms, so they stay in step; it doubles as the roadmap. Windows is a C# WinUI 3 app
on Saker's own WebKit build. macOS (planned) is a native Swift app on the system WebKit, with no shared code.
Each feature is **shared** (both platforms should have it) or specific to one platform, in which case it names
its counterpart on the other.

A Windows feature is marked done or partial only with evidence from the project's test records; **Unknown**
means it has not been measured yet.

**To edit:** change [`features.yaml`](features.yaml), then run
`uv run --with pyyaml python tools/features/generate.py` and commit both files. Pull requests run
`generate.py --check`, which fails if the YAML is invalid or this page is out of date.
Labels for issues and pull requests: `platform:windows`, `platform:macos`, `platform:both`.

## Status legend

| Status | Meaning |
| --- | --- |
| ✅ Done | Works in the current release, with evidence. |
| 🟡 Partial | Works with known gaps, or only some of it is built. |
| 🗓️ Planned | Not built yet; on the roadmap. |
| ➖ Not applicable | The engine or platform cannot do it, or Saker deliberately leaves it out. |
| ❔ Unknown | Not measured or tested yet. |

## Summary

| Area | Features | Windows ✅ | Windows 🟡 | Windows 🗓️ | macOS ✅ | macOS 🟡 | macOS 🗓️ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| [Browsing core](#browsing-core) | 15 | 14 | 1 | 0 | 10 | 5 | 0 |
| [Tabs](#tabs) | 8 | 5 | 2 | 1 | 6 | 1 | 1 |
| [Browsing data](#browsing-data) | 5 | 3 | 1 | 1 | 3 | 2 | 0 |
| [Import from other browsers](#import-from-other-browsers) | 33 | 0 | 20 | 9 | 0 | 11 | 19 |
| [Passwords and autofill](#passwords-and-autofill) | 6 | 0 | 3 | 1 | 0 | 0 | 5 |
| [Privacy](#privacy) | 10 | 1 | 2 | 3 | 5 | 0 | 5 |
| [Security](#security) | 12 | 2 | 2 | 4 | 5 | 0 | 6 |
| [Networking](#networking) | 6 | 0 | 0 | 3 | 0 | 0 | 6 |
| [Extensions](#extensions) | 24 | 3 | 14 | 6 | 0 | 3 | 0 |
| [Profiles](#profiles) | 2 | 1 | 0 | 1 | 1 | 0 | 1 |
| [Updates](#updates) | 4 | 0 | 4 | 0 | 0 | 0 | 4 |
| [Media](#media) | 18 | 1 | 5 | 3 | 3 | 10 | 3 |
| [Web platform](#web-platform) | 20 | 1 | 4 | 6 | 5 | 8 | 5 |
| [Operating system integration](#operating-system-integration) | 11 | 0 | 2 | 6 | 1 | 3 | 6 |
| [Built-in tools](#built-in-tools) | 9 | 1 | 0 | 7 | 1 | 1 | 7 |
| [Sync](#sync) | 2 | 0 | 0 | 2 | 0 | 0 | 2 |
| [Languages](#languages) | 4 | 0 | 0 | 2 | 0 | 0 | 4 |
| [Accessibility](#accessibility) | 3 | 0 | 1 | 0 | 0 | 2 | 1 |
| [Reliability](#reliability) | 5 | 2 | 1 | 1 | 2 | 0 | 2 |
| [Management](#management) | 4 | 0 | 0 | 3 | 0 | 0 | 3 |
| [Distribution](#distribution) | 6 | 2 | 1 | 1 | 0 | 0 | 2 |
| [Quality targets](#quality-targets) | 6 | 0 | 4 | 0 | 0 | 0 | 6 |
| [Developer](#developer) | 4 | 2 | 2 | 0 | 1 | 1 | 2 |
| **Total** | **217** | **38** | **69** | **60** | **43** | **47** | **90** |

## Browsing core

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Address bar and search**<br>Type an address or a search; Saker tells them apart and sends searches to the chosen provider. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Address/search classification, provider settings, address drafts and error recovery (implemented-capabilities.md B02, B16).<br>**macOS:** Address/search classification matching Windows, the chosen provider (none by default), address drafts and error messages (test record 2026-11-29-m4-settings-and-data.md). |
| **Address suggestions**<br>Suggestions from your history and bookmarks as you type. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Local history and bookmark suggestions (implemented-capabilities.md B17).<br>**macOS:** History and bookmark suggestions with keyboard selection (test record 2026-11-29-m3-browsing-data.md).<br>**Privacy:** Local suggestions never leave the device. |
| **Find in page**<br>Search the page, with next and previous results. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Engine Find with next/previous (implemented-capabilities.md B06).<br>**macOS:** Find bar with next/previous and not-found state (test record 2026-11-29-m2-everyday-browsing.md). |
| **Page zoom**<br>Zoom each tab in and out, and reset it. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Per-tab zoom and reset; zoom survives session restore (implemented-capabilities.md B07).<br>**macOS:** Per-tab zoom with indicator and reset (test record 2026-11-29-m2-everyday-browsing.md). Zoom does not persist yet (no session restore). |
| **Print and save as PDF**<br>Print a page or save it as a PDF, with a print preview. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Native print preview and print-to-PDF through WebKit print layout; still in alpha validation (saker-feature-changelog.md, documents-and-printing.md).<br>**macOS:** System print panel with preview and PDF menu (test record 2026-11-29-m4-settings-and-data.md). Saving a PDF and printing to paper not yet checked. |
| **Page dialogs**<br>Website alert, confirm and prompt dialogs, and the warning before leaving a page with unsaved changes. | Shared | ✅ Done | 🟡 Partial | Must | **Windows:** alert/confirm/prompt and beforeunload protection (implemented-capabilities.md B08, B09).<br>**macOS:** alert, confirm and prompt as sheets (test record 2026-11-29-m2-everyday-browsing.md). No warning before leaving a page with unsaved changes.<br>**Differences:** macOS: the system WebKit has no public API for the beforeunload prompt, so Saker cannot warn before leaving a page with unsaved changes. |
| **Pop-ups and website-opened tabs**<br>Websites can open related tabs; unwanted pop-ups are held back. | Shared | ✅ Done | 🟡 Partial | Must | **Windows:** Website-created tabs and pop-up policy (implemented-capabilities.md B10).<br>**macOS:** Website-opened tabs from a click; opens without a click are blocked by WebKit, with no notice or way to allow them yet (test record 2026-11-28-m1-browser-shell.md). |
| **Downloads**<br>A downloads panel with progress, retry, cancel, copy link and show in folder. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Download manager and panel (implemented-capabilities.md B13, saker-feature-changelog.md). The list covers the current session; imported download history is a separate archive.<br>**macOS:** Downloads panel with progress, cancel, retry, copy link and show in Finder; files go to Downloads without overwriting and are quarantined (test record 2026-11-29-m2-everyday-browsing.md). The list covers the current session. |
| **File uploads**<br>Choose files to upload with the system file picker. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Upload/file chooser (implemented-capabilities.md B12).<br>**macOS:** System file picker as a sheet (test record 2026-11-29-m2-everyday-browsing.md). |
| **Website sign-in prompts**<br>HTTP Basic and Digest sign-in prompts, with cancel. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Basic/Digest authentication handling (implemented-capabilities.md B14). Proxy authentication not covered.<br>**macOS:** Basic and Digest prompts with cancel, retry message and plain-HTTP warning (test record 2026-11-29-m2-everyday-browsing.md). Proxy authentication not covered. |
| **Page and link context menus**<br>Right-click actions for pages, links and images. | Shared | ✅ Done | 🟡 Partial | Must | **Windows:** Page/link context actions (implemented-capabilities.md B24).<br>**macOS:** WebKit page, link and image menus, with links opening in tabs (test record 2026-11-29-m2-everyday-browsing.md). Saving a linked file or image is missing: WebKit gives those downloads only to a private delegate. |
| **Start page with favourites**<br>A start and home page that shows your favourites. | Shared | ✅ Done | ✅ Done | Should | **Windows:** Favorites start/home page (implemented-capabilities.md B27).<br>**macOS:** Blank tabs show shortcuts and the first eight bookmarks as favourites, as on Windows (test record 2026-11-29-m4-settings-and-data.md). |
| **First-launch setup**<br>A step-by-step setup at first launch for data, search, password manager, ad blocker, add-ons and startup, which can be finished later and reopened. | Shared | ✅ Done | ✅ Done | Should | **Windows:** Eight steps from profile to ready, with resume and a menu entry (first-launch-setup.md, first-launch-extension-catalog.md).<br>**macOS:** Eight steps: your profile, bookmarks, search, passwords, ad blocking, useful extensions, startup, ready; installed Safari extensions can be turned on and well-known ones link to the App Store; Finish later resumes at the same step; Saker › Set Up Saker… reopens it. (test record 2026-11-30-m12-setup-wizard.md).<br>**Differences:** macOS: no PDF or download-folder step, because PDFs open in the tab and downloads go to Downloads; extensions come from the App Store, so setup turns on installed ones and links to the App Store instead of installing. |
| **Open local files**<br>Open HTML and other files from disk. | Shared | ✅ Done | ✅ Done | Should | **Windows:** Local file opening (implemented-capabilities.md B28).<br>**macOS:** File › Open File… and files sent by other apps; WebKit may read only the chosen file (test record 2026-11-29-m6-system-integration.md). |
| **Native form controls**<br>Website buttons, fields, menus and date and colour pickers look and behave like the system's own. | Shared | ✅ Done | 🟡 Partial | Should | **Windows:** Windows 11 styled controls and native date/colour pickers, light and dark (website-controls.md, saker-feature-changelog.md).<br>**macOS:** The system WebKit draws native macOS controls; select menus open (test record 2026-11-29-m2-everyday-browsing.md). Date and colour pickers not yet checked. |

## Tabs

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Tabs and keyboard shortcuts**<br>Independent tabs with the usual keyboard shortcuts. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Independent tabs and shortcuts (implemented-capabilities.md B03).<br>**macOS:** Tabs with ⌘T, ⌘W, ⌘N, ⌘L, ⌘[ ⌘], ⌃Tab, ⌘1–9; ⌘-click and middle-click open background tabs, ⌘⇧-click a foreground tab (test record 2026-11-28-m1-browser-shell.md). |
| **Reorder, duplicate, search and close tabs**<br>Drag tabs to reorder, duplicate a tab, search open tabs and close several at once. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Tab reorder, duplicate, search and bulk close (implemented-capabilities.md B04).<br>**macOS:** Drag to reorder, duplicate, search tabs (⇧⌘A), close other tabs and tabs to the right (test record 2026-11-29-m5-tabs-and-windows.md). |
| **Pinned tabs**<br>Pin tabs so they stay at the start of the tab strip. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Pin/unpin (implemented-capabilities.md B04, saker-feature-changelog.md).<br>**macOS:** Pin and unpin from the tab menu; pinned tabs stay first and are restored with the session (test record 2026-11-29-m5-tabs-and-windows.md). |
| **Mute a tab**<br>Silence a tab that plays sound. | Shared | ✅ Done | ✅ Done | Should | **Windows:** Audio mute (implemented-capabilities.md B26).<br>**macOS:** Speaker on tabs playing sound, crossed out when muted; mute from the speaker, the tab menu or Window › Mute Tab (⌃⌘M); kept through sleep and restarts and reported to extensions (test record 2026-11-30-m14-tab-mute.md).<br>**Differences:** macOS: the system WebKit has no public mute, so Saker uses WebKit's private page-mute state; a future macOS could remove it. |
| **Sleeping tabs**<br>Unused tabs are put to sleep to save memory and power, and wake when you return. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** Manual discard/restore with activity guards only; automatic sleeping is not built (implemented-capabilities.md B29, resource-controls.md, performance-and-power.md).<br>**macOS:** Sleep Tab, and automatic sleeping of background tabs unused for a set time (60 minutes by default); tabs playing media stay awake (test record 2026-11-29-m8-security-and-resilience.md). |
| **Reopen closed tabs**<br>Bring back recently closed tabs with their back and forward history. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Works within the window; the list is memory-only and is lost on restart (implemented-capabilities.md B05).<br>**macOS:** ⌘⇧T reopens the last 10 closed tabs of the window with back/forward history; the list is memory-only, as on Windows (test record 2026-11-29-m3-browsing-data.md). |
| **Session restore**<br>Tabs and windows come back when Saker starts; background tabs load only when selected. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Session metadata and startup restoration with deferred background tabs, tested with 500 tabs (implemented-capabilities.md B21, performance-and-power.md). Form contents are not restored.<br>**macOS:** Windows and tabs come back with back/forward history; background tabs load when selected; can be turned off in Settings (test records 2026-11-29-m3-browsing-data.md, 2026-11-29-m4-settings-and-data.md). Only small sessions tested. |
| **Tab groups**<br>Group tabs under a name and colour, and collapse a group. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** No tab groups in the shell (gap-analysis.md). |

## Browsing data

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **History**<br>Search your browsing history and delete entries. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Persistent history with search and deletion (implemented-capabilities.md B19).<br>**macOS:** Searchable history with delete and Clear History; kept 90 days by default or until cleared, up to 50,000 visits (test records 2026-11-29-m3-browsing-data.md, 2026-11-29-m4-settings-and-data.md). |
| **Bookmarks and favourites**<br>Bookmarks in folders, with search and a favourites start page. | Shared | ✅ Done | 🟡 Partial | Must | **Windows:** Bookmarks, folders and search (implemented-capabilities.md B18).<br>**macOS:** Bookmarks with folder names and search (test record 2026-11-29-m3-browsing-data.md). No favourites start page yet. |
| **Reading List**<br>Save pages to read later, mark them read or unread, and search them. | Shared | ✅ Done | ✅ Done | Should | **Windows:** Reading List with read/unread state, search, editing and import (implemented-capabilities.md B31, reading-list.md). No offline copies.<br>**macOS:** Add to Reading List (⇧⌘D); a Reading List window with All/Unread/Read, search, open (marks read), mark read or unread, edit and delete; Safari's Reading List imported from its export. No offline copies (test record 2026-11-30-m13-safety-reading-import.md). |
| **Export bookmarks and data**<br>Export bookmarks, history and other data in standard formats for use in another browser. | Shared | 🗓️ Planned | 🟡 Partial | Should | **Windows:** Import exists; no export route is documented (browser-import.md).<br>**macOS:** Bookmarks export to the standard bookmark HTML file (test record 2026-11-29-m7-capabilities.md). History export is not built. |
| **Clear browsing data**<br>Clear history, cookies, cache and other data by category and time range. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** Category-based clearing; all-site and all-time support is narrower than other browsers (implemented-capabilities.md B23).<br>**macOS:** History, cookies and website data, and cached files, over five time ranges (test record 2026-11-29-m4-settings-and-data.md); history range clearing unit-tested. |

## Import from other browsers

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Chrome: bookmarks**<br>Import bookmarks and folders from Chrome. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Exported HTML or profile bookmark JSON; encrypted bookmark files are left out. Tested with invented data, not yet with real profiles (browser-import.md).<br>**macOS:** From the profile folder (Bookmarks JSON) through File › Import from Chrome or Edge, or an exported HTML file. The profile reader was checked against this Mac's real Chrome profile and with invented data (test record 2026-11-30-m16-access-import-media.md). |
| **Chrome: history**<br>Import browsing history from Chrome. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Read-only copy of the History database or Chrome's history JSON; invented-data tests (browser-import.md).<br>**macOS:** Every visit from a private copy of the profile's History database (most recent 200,000), or Chrome's history JSON export. Read this Mac's real Chrome profile (47 visits shown for review, not imported) and imported invented data (test record 2026-11-30-m16-access-import-media.md). |
| **Chrome: open tabs and sessions**<br>Import a saved Chrome session and open its tabs. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Explicitly selected cleartext session files only; encrypted sessions are refused (browser-import.md, session-import.md). |
| **Chrome: addresses and form data**<br>Import saved addresses and form entries from Chrome. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Specific Web Data schema versions only (browser-import.md, address-import.md, chromium-form-history.md). |
| **Chrome: search engines and settings**<br>Import the search engine choice, custom search engines and download folder from Chrome. | Shared | 🟡 Partial | 🟡 Partial | Should | **Windows:** Four built-in search providers, custom engines and download folder; other settings are not imported (search-provider-import.md, custom-search-engines.md).<br>**macOS:** The stored default search engine from Preferences, only when exactly a built-in provider, as on Windows. Custom search engines and the download folder are not imported (test record 2026-11-30-m16-access-import-media.md). |
| **Chrome: extension list**<br>See which extensions you used in Chrome, to find Saker equivalents. | Shared | 🟡 Partial | 🗓️ Planned | Later | **Windows:** Inventory only; no package conversion or extension data (browser-import.md). |
| **Chrome: Reading List**<br>Import Chrome's Reading List. | Shared | 🟡 Partial | 🗓️ Planned | Later | **Windows:** Through a companion export; no direct profile adapter (reading-list.md, browser-import.md). |
| **Chrome: download history**<br>Import the list of past downloads from Chrome. | Shared | 🟡 Partial | 🗓️ Planned | Later | **Windows:** Opt-in, into a separate searchable archive; files are not copied (download-history-import.md). |
| **Chrome: cookies and sign-ins**<br>Stay signed in to websites after switching from Chrome. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** No adapter; Chrome encrypts cookies and device-bound sessions need fresh sign-in (browser-import.md). |
| **Edge: bookmarks**<br>Import favourites and folders from Edge. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Same Chromium routes as Chrome (browser-import.md).<br>**macOS:** Same profile-folder reader as Chrome, or an exported HTML file; not yet tried with a real Edge profile (test record 2026-11-30-m16-access-import-media.md). |
| **Edge: history**<br>Import browsing history from Edge. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Same Chromium routes as Chrome (browser-import.md).<br>**macOS:** Same History reader as Chrome; not yet tried with a real Edge profile (test record 2026-11-30-m16-access-import-media.md). |
| **Edge: open tabs and sessions**<br>Import a saved Edge session and open its tabs. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Cleartext session files only (browser-import.md). |
| **Edge: addresses and form data**<br>Import saved addresses and form entries from Edge. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Specific Web Data schema versions only (browser-import.md). |
| **Edge: search engines and settings**<br>Import the search engine choice, custom search engines and download folder from Edge. | Shared | 🟡 Partial | 🟡 Partial | Should | **Windows:** Same subset as Chrome (search-provider-import.md, custom-search-engines.md).<br>**macOS:** Same search-engine rule as Chrome; not yet tried with a real Edge profile (test record 2026-11-30-m16-access-import-media.md). |
| **Edge: extension list**<br>See which extensions you used in Edge. | Shared | 🟡 Partial | 🗓️ Planned | Later | **Windows:** Inventory only (browser-import.md). |
| **Edge: Reading List**<br>Import Edge's reading list. | Shared | ❔ Unknown | 🗓️ Planned | Later | **Windows:** The companion route was tested with Chrome only (reading-list.md). |
| **Edge: download history**<br>Import the list of past downloads from Edge. | Shared | 🟡 Partial | 🗓️ Planned | Later | **Windows:** Opt-in separate archive (download-history-import.md). |
| **Edge: cookies and sign-ins**<br>Stay signed in to websites after switching from Edge. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** No adapter (browser-import.md). |
| **Firefox: bookmarks**<br>Import bookmarks and folders from Firefox. | Shared | 🗓️ Planned | 🟡 Partial | Must | **Windows:** No Firefox data importer yet (browser-import.md).<br>**macOS:** From the exported bookmark HTML file or Safari's export ZIP, with nested folders (test record 2026-11-29-m7-capabilities.md, test record 2026-11-30-m13-safety-reading-import.md). Tested with invented files; a real Safari export is not yet verified. |
| **Firefox: history**<br>Import browsing history from Firefox. | Shared | 🗓️ Planned | 🗓️ Planned | Must |  |
| **Firefox: open tabs and sessions**<br>Import Firefox's saved session. | Shared | 🗓️ Planned | 🗓️ Planned | Should |  |
| **Firefox: addresses and form data**<br>Import saved addresses and form entries from Firefox. | Shared | 🗓️ Planned | 🗓️ Planned | Should |  |
| **Firefox: search engines and settings**<br>Import search engines and basic settings from Firefox. | Shared | 🗓️ Planned | 🗓️ Planned | Should |  |
| **Firefox: extensions**<br>Bring over Firefox extensions that Saker can run. | Windows only<br>pairs with Safari: web extensions | 🗓️ Planned | ➖ Not applicable | Later | **Windows:** Saker can install Firefox packages from AMO; no migration from a Firefox profile yet (browser-import.md). |
| **Firefox: cookies and sign-ins**<br>Stay signed in to websites after switching from Firefox. | Shared | 🗓️ Planned | 🗓️ Planned | Later |  |
| **Safari: bookmarks**<br>Import bookmarks from Safari. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** From Safari's export ZIP (browser-import.md).<br>**macOS:** From the exported bookmark HTML file or Safari's export ZIP, with nested folders (test record 2026-11-29-m7-capabilities.md, test record 2026-11-30-m13-safety-reading-import.md). Tested with invented files; a real Safari export is not yet verified. |
| **Safari: history**<br>Import browsing history from Safari. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** From Safari's export ZIP; Safari exports only the latest visit per page (browser-import.md).<br>**macOS:** From Safari's export ZIP or its History.json (schema version 1), as on Windows: the latest visit per page; visits older than the history setting are left out. Tested with invented files; a real Safari export is not yet verified (test record 2026-11-30-m13-safety-reading-import.md). |
| **Safari: Reading List**<br>Import Safari's Reading List. | Shared | 🟡 Partial | 🟡 Partial | Should | **Windows:** From Safari's export (browser-import.md, reading-list.md).<br>**macOS:** From the com.apple.ReadingList folder in Safari's bookmarks export, imported as unread. Tested with invented files (test record 2026-11-30-m13-safety-reading-import.md). |
| **Safari: addresses**<br>Import addresses from Safari and Contacts. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** From a Contacts vCard 3 export (browser-import.md, address-import.md). |
| **Safari: extension list**<br>See which extensions you used in Safari. | Windows only<br>pairs with Safari: web extensions | 🟡 Partial | ➖ Not applicable | Later | **Windows:** Inventory from the export ZIP (browser-import.md). |
| **Safari: web extensions**<br>Use the Safari web extensions you already have installed. | macOS only<br>pairs with Safari: extension list | ➖ Not applicable | 🟡 Partial | Should | **macOS:** Installed Safari web extensions are listed in Settings › Extensions and first-launch setup and can be turned on (test record 2026-11-30-m10-safari-extensions.md).<br>**Needs:** Safari web extensions |
| **Safari: open tabs**<br>Import Safari's open tabs. | Shared | ➖ Not applicable | 🗓️ Planned | Later | **Windows:** Safari's export ZIP has no tabs (browser-import.md). |
| **Passwords from other browsers**<br>Move saved passwords into your password manager. | Shared | ➖ Not applicable | ➖ Not applicable | Must | **Windows:** By design Saker keeps no passwords; import them into your password manager (browser-import.md, implemented-capabilities.md).<br>**macOS:** Same design: passwords live in the password manager.<br>**Needs:** Password manager extensions |

## Passwords and autofill

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Password manager extensions**<br>Save and fill passwords with an established password manager such as 1Password or Bitwarden. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** 1Password save and basic autofill confirmed in focused use; Bitwarden stays disabled until missing APIs exist (1password-integration.md, gap-analysis.md).<br>**macOS:** Through Safari web extensions or the system's password AutoFill. |
| **Password manager desktop app connection**<br>Unlock the browser extension with the password manager's desktop app. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** 1Password desktop connection through native messaging; pairing is still being validated (1password-integration.md, saker-feature-changelog.md). |
| **Built-in password manager**<br>A password store inside the browser. | Shared | ➖ Not applicable | ➖ Not applicable | Later | **Windows:** Retired by design; Saker relies on external password managers (implemented-capabilities.md, browser-import.md).<br>**macOS:** Same design. |
| **Passkeys through a password manager**<br>Sign in with passkeys stored in your password manager. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** Not accepted for 1Password; needs WebAuthn bridging (gap-analysis.md).<br>**Needs:** WebAuthn and passkeys |
| **Address and form autofill**<br>Fill saved addresses and form values. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Encrypted contact and form-value storage with explicit fill; automatic address autofill is not built (implemented-capabilities.md B30, saved-form-values.md). |
| **Payment card autofill**<br>Fill payment cards from your password manager or wallet. | Shared | ➖ Not applicable | 🗓️ Planned | Later | **Windows:** Built-in card storage retired; cards come from the password manager (implemented-capabilities.md).<br>**macOS:** Apple Pay on the web is a separate option on the system WebKit. |

## Privacy

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **No telemetry**<br>Saker sends no usage data; reports are sent only when you choose to. | Shared | ✅ Done | ✅ Done | Must | **Windows:** No automatic telemetry, upload or log attachment (saker-feedback.md).<br>**macOS:** Saker makes no network requests of its own; only pages the user opens and their downloads (test record 2026-11-29-m6-system-integration.md).<br>**Privacy:** No analytics or usage pings. |
| **Crash reports you choose to send**<br>After a crash, you can choose to send a report; nothing is sent automatically. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** No crash reporter; renderer crashes recover locally (implemented-capabilities.md B11).<br>**Privacy:** Opt-in per report; reports must not contain page contents or addresses unless shown to the user. |
| **Third-party cookie blocking**<br>Block cookies from sites other than the one you are visiting. | Shared | ❔ Unknown | ✅ Done | Must | **Windows:** Not measured.<br>**macOS:** A cross-site iframe cannot set or read cookies (test record 2026-11-29-m7-capabilities.md). |
| **Storage partitioning**<br>Embedded sites get separate storage on each site, so they cannot track you across sites. | Shared | ❔ Unknown | ✅ Done | Must | **Windows:** Not measured.<br>**macOS:** Cross-site iframe storage is partitioned from the same site at top level (test record 2026-11-29-m7-capabilities.md). |
| **Tracker and ad blocking**<br>Block trackers and ads, with an established content blocker. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** uBlock Origin installs, blocks and shows its popup; requests from workers, WebSockets and beacons are not filtered (gap-analysis.md, published-ublock-origin-runtime.md).<br>**macOS:** Safari content blockers and web extensions. |
| **Fingerprinting protection**<br>Reduce the details websites can use to recognise your device. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Not measured. |
| **[Global Privacy Control](https://privacycg.github.io/gpc-spec/)**<br>Tell websites not to sell or share your data. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **macOS:** navigator.globalPrivacyControl is undefined in the system WebKit (test record 2026-11-29-m7-capabilities.md). |
| **Referrer trimming**<br>Send only the site, not the full address, when you follow a link to another site. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Not measured. |
| **Private windows**<br>Browse without saving history, cookies or site data after the window closes. | Shared | 🗓️ Planned | ✅ Done | Must | **Windows:** Needs non-persistent data stores per private window and a private-window mode (gap-analysis.md).<br>**macOS:** ⇧⌘N; each private window has its own in-memory website data, records no history and is never restored (test record 2026-11-29-m5-tabs-and-windows.md). |
| **Per-site permissions and data**<br>See and change each site's permissions, and reset them. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** Site information and remembered per-site permissions with reset; in alpha validation (site-information-permissions.md, saker-feature-changelog.md). Per-site data removal is not separate yet.<br>**macOS:** Settings › Websites lists remembered permissions and the sites storing data, each removable (test record 2026-11-29-m9-site-permissions.md). |

## Security

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Engine security updates**<br>WebKit security fixes reach Saker users quickly and on a regular schedule. | Shared | 🗓️ Planned | 🗓️ Planned | Must | **Windows:** Saker ships its own pinned WebKit build; no regular cadence for merging upstream security fixes is set yet (project-status.md). Planned: merge and release upstream security fixes on a fixed schedule, with out-of-band releases for exploited bugs.<br>**macOS:** Apple patches the system WebKit through macOS and Safari updates; Saker inherits them.<br>**Differences:** Windows carries the whole engine-update burden; macOS gets it from the OS. |
| **Renderer sandbox**<br>Web content runs in a locked-down process that cannot read your files or start programs. | Shared | ✅ Done | 🗓️ Planned | Must | **Windows:** Renderers run in an AppContainer with zero capabilities and low integrity, with launch hardening (windows-renderer-sandbox.md). Full site isolation is not established.<br>**macOS:** The system WebKit sandboxes its processes. |
| **Site isolation**<br>Each site runs in its own process. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Cross-process frames exist; full site isolation not established (windows-renderer-sandbox.md). |
| **Verified extension reads**<br>Extension files are checked for tampering each time they are read. | Windows only | ✅ Done | ➖ Not applicable | Must | **Windows:** Package hashing and identity checks at use (saker-feature-changelog.md, extension-verified-reads-design.md). Further fixes are adopted in source and not yet released (project-status.md).<br>**macOS:** The system manages Safari web extension signing. |
| **HTTPS-only mode**<br>Upgrade every connection to HTTPS, and warn before loading an insecure page. | Shared | 🗓️ Planned | ✅ Done | Must | **macOS:** Setting (off by default): http pages are tried over https; without a secure version Saker asks before opening the http page (test record 2026-11-29-m8-security-and-resilience.md). |
| **Connection and certificate details**<br>See a site's connection security and certificate chain. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** Site information shows transport, mixed-content and legacy-TLS state and the real certificate chain; in alpha validation (site-information-permissions.md, saker-feature-changelog.md).<br>**macOS:** Padlock shows secure, partly insecure or not secure; Show Certificate opens the macOS certificate panel with the chain (test record 2026-11-29-m6-system-integration.md). |
| **Certificate error pages**<br>A clear warning page when a site's certificate is invalid. | Shared | ❔ Unknown | ✅ Done | Must | **Windows:** Not measured.<br>**macOS:** Untrusted certificates show This connection is not private, with no bypass (test record 2026-11-29-m8-security-and-resilience.md). |
| **Client certificates**<br>Sign in to sites that ask for a certificate from your system store or smart card. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** A separate capability check in the backlog (functionality-backlog.md F09, F35). |
| **HSTS**<br>Sites that require HTTPS are always loaded over HTTPS. | Shared | ❔ Unknown | 🗓️ Planned | Must | **Windows:** Not measured. |
| **Mixed-content blocking**<br>Block insecure scripts and frames on secure pages, and upgrade insecure images. | Shared | ❔ Unknown | ✅ Done | Must | **Windows:** Site information reports mixed content (site-information-permissions.md); blocking behaviour not measured.<br>**macOS:** Insecure scripts are blocked on secure pages; insecure images appear upgraded (test record 2026-11-29-m8-security-and-resilience.md). |
| **Dangerous site warnings**<br>Warn before opening known phishing and malware sites. | Shared | 🗓️ Planned | ✅ Done | Should | **macOS:** WebKit's Safe Browsing warnings, through Apple's service: a known phishing test page shows the Deceptive Website Warning. Settings › Privacy & Security › Warn about dangerous websites (on by default) (test record 2026-11-30-m13-safety-reading-import.md).<br>**Differences:** macOS: the App Sandbox needs a lookup exception for Safari's Safe Browsing service, approved 2026-11-30.<br>**Privacy:** Must use a privacy-preserving lookup (hashed prefixes), not full addresses.<br>**Licensing:** Any blocklist service must allow use in a third-party browser. |
| **Download safety**<br>Mark downloads as coming from the internet, and warn about dangerous files. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Completed files get Internet-zone Mark of the Web metadata and Windows association checks; no reputation service (file-exchange.md, downloads-toolbar.md).<br>**macOS:** Quarantine attribute and Gatekeeper. |

## Networking

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **HTTP/2**<br>Faster page loads over HTTP/2. | Shared | ❔ Unknown | 🗓️ Planned | Must | **Windows:** curl network backend; not measured (gpl-publication-plan.md lists it for acceptance). |
| **HTTP/3 (QUIC)**<br>HTTP/3 where sites offer it. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Needs a curl/ngtcp2 rebuild; not measured (gpl-publication-plan.md). |
| **IPv6**<br>Connect over IPv6 networks. | Shared | ❔ Unknown | 🗓️ Planned | Must | **Windows:** Not measured. |
| **Encrypted DNS (DNS over HTTPS)**<br>Look up sites over encrypted DNS, using the system setting or a chosen provider. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **macOS:** The system's encrypted DNS settings apply. |
| **Proxy support**<br>Use the system proxy, PAC scripts and authenticated proxies. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** System proxy/PAC and authenticated proxy in the backlog (functionality-backlog.md F35). |
| **Network changes and offline**<br>Recover cleanly from VPN changes, going offline and DNS failures. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** Backlog item (functionality-backlog.md F35). |

## Extensions

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Firefox extensions (WebExtensions)**<br>Install Firefox-style extensions from addons.mozilla.org or a file. | Windows only<br>pairs with Safari web extensions | 🟡 Partial | ➖ Not applicable | Must | **Windows:** About 11 of 51 API namespaces supported and 19 partial; MV2 pages work, MV3 pages embedded in websites do not (gap-analysis.md).<br>**macOS:** macOS uses Safari web extensions. |
| **Safari web extensions**<br>Install Safari web extensions from the App Store. | macOS only<br>pairs with Firefox extensions (WebExtensions) | ➖ Not applicable | 🟡 Partial | Must | **Windows:** Windows uses Firefox extensions.<br>**macOS:** Installed Safari web extensions are found and run through WKWebExtension: blocking rules (uBlock Origin Lite), content scripts, options pages, private-window access, tab and window events. Native messaging to the extension's app is not available (test record 2026-11-30-m10-safari-extensions.md).<br>**Differences:** macOS: extensions that talk to their own app (native messaging, for example 1Password) do not fully work, because the system WebKit gives other browsers no public way to reach those apps. |
| **Extension store and review**<br>Find, review permissions for and install extensions, with a first-launch catalogue. | Shared | ✅ Done | 🟡 Partial | Must | **Windows:** Local and official AMO registry, capability review and provider choice (implemented-capabilities.md E01, first-launch-extension-catalog.md).<br>**macOS:** Settings › Extensions lists Safari web extensions installed from the App Store; turning one on shows a review of its permissions and website access first (test record 2026-11-30-m10-safari-extensions.md).<br>**Differences:** macOS: extensions are installed from the App Store; Saker has no catalogue of its own, and first-launch setup suggests a few well-known Safari extensions by linking to their App Store pages. |
| **Toolbar buttons and popups**<br>Pin extension buttons to the toolbar and open their popups and options. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** action/browserAction with popups, badges and pinning; enable/disable missing (gap-analysis.md, implemented-capabilities.md E07).<br>**macOS:** Toolbar buttons with icons and badges, popups, options pages and turning extensions on and off; pinning or hiding buttons is not yet available (test record 2026-11-30-m10-safari-extensions.md). |
| **API: runtime and messaging**<br>Extension messaging, lifecycle events and manifest access. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** Messaging, ports, lifecycle; missing getBackgroundPage, reload, web-page messaging (gap-analysis.md). |
| **API: background pages and event pages**<br>Extension background scripts that sleep and wake. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** Persistent and event pages; MV3 add-ons that also declare service_worker are wrongly disabled; module backgrounds unverified (gap-analysis.md). |
| **API: tabs and windows**<br>Extensions can list, open, move and watch tabs and windows. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** Core operations and events; missing captureVisibleTab, discard, zoom, goBack/goForward and windows.remove (gap-analysis.md). |
| **API: storage**<br>Extension local, sync, session and managed storage. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** local and session supported; sync is a local replica only; managed is always empty (gap-analysis.md). |
| **API: content scripts and scripting**<br>Extensions can run scripts and styles in pages. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** Static ISOLATED and MAIN worlds; programmatic and registered scripts are ISOLATED only; Xray helpers missing (gap-analysis.md). |
| **API: userScripts**<br>User script managers such as Tampermonkey and Violentmonkey. | Windows only | 🗓️ Planned | ➖ Not applicable | Should | **Windows:** No namespace (gap-analysis.md). |
| **API: webRequest**<br>Extensions can inspect, block and change network requests. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** Blocking, redirects, headers and filterResponseData for frame requests; workers, WebSockets, beacons and sync XHR not covered (gap-analysis.md). |
| **API: declarativeNetRequest**<br>Rule-based request blocking for MV3 extensions. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** modifyHeaders on session rules only; block/redirect/upgrade need content extensions in the engine (gap-analysis.md). |
| **API: menus, commands, notifications**<br>Extension context menus, keyboard shortcuts and notifications. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** commands and notifications supported; menus partial (gap-analysis.md, extension-context-menus.md). |
| **API: sidebarAction and pageAction**<br>Extension sidebars and address-bar buttons. | Windows only | 🗓️ Planned | ➖ Not applicable | Should | **Windows:** Both keys disable the add-on today (gap-analysis.md).<br>**Needs:** Sidebar |
| **API: alarms, idle, dns, publicSuffix**<br>Timers, idle state and network helpers for extensions. | Windows only | ✅ Done | ➖ Not applicable | Should | **Windows:** Supported, with idle wake (gap-analysis.md, extension-alarms.md). |
| **API: webNavigation**<br>Extensions can follow page and frame navigation. | Windows only | ✅ Done | ➖ Not applicable | Should | **Windows:** Eight events plus getFrame/getAllFrames; onTabReplaced missing (gap-analysis.md). |
| **API: cookies and containers**<br>Extensions can read cookies, and containers keep sites apart. | Windows only | 🗓️ Planned | ➖ Not applicable | Should | **Windows:** Needs new engine cookie exports and per-container data stores (gap-analysis.md). |
| **API: history, bookmarks, sessions, topSites**<br>Extensions can use the browser's own data. | Windows only | 🗓️ Planned | ➖ Not applicable | Should | **Windows:** Shell-only work over existing features (gap-analysis.md). |
| **API: downloads**<br>Extensions can start and manage downloads. | Windows only | 🟡 Partial | ➖ Not applicable | Should | **Windows:** Blob URLs with a filename, cancel and onChanged only (gap-analysis.md, extension-downloads.md). |
| **API: identity**<br>Extensions can sign you in to their service. | Windows only | 🗓️ Planned | ➖ Not applicable | Should | **Windows:** Blocks Grammarly, Return YouTube Dislike and SingleFile (gap-analysis.md). |
| **API: privacy, proxy, browsingData**<br>Extensions can change privacy settings, proxies and clear data. | Windows only | 🟡 Partial | ➖ Not applicable | Later | **Windows:** Five privacy settings only; proxy and browsingData missing (gap-analysis.md). |
| **API: native messaging**<br>Extensions can talk to a desktop app, such as a password manager. | Windows only | 🟡 Partial | ➖ Not applicable | Must | **Windows:** Used by the 1Password desktop connection (gap-analysis.md, native-extension-bridge.md). |
| **API: theme, i18n, permissions, management**<br>Extension themes, translations, optional permissions and extension management. | Windows only | 🟡 Partial | ➖ Not applicable | Should | **Windows:** Dynamic themes and permissions supported; static themes disable the add-on; management partial (gap-analysis.md). |
| **API: devtools and omnibox**<br>Extension panels in the inspector and address-bar keywords. | Windows only | 🗓️ Planned | ➖ Not applicable | Later | **Windows:** devtools needs an engine rebuild with inspector extensions (gap-analysis.md). |

## Profiles

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Named profiles**<br>Keep browsing data, settings and extensions apart in separate profiles. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Named profiles from first-launch setup (saker-feature-changelog.md, first-launch-setup.md, profile-storage.md).<br>**macOS:** Create, rename and switch profiles (Saker › Profiles…, Switch to Profile, setup's first step); each has its own history, bookmarks, Reading List, settings, session, extensions and WebKit website data; switching saves and restarts Saker, as on Windows; up to 32 (test record 2026-11-30-m15-named-profiles.md). |
| **Guest profile**<br>A temporary profile for someone else, removed on close. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Needs:** Private windows |

## Updates

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Release and Development channels**<br>Choose stable releases or development builds in Settings or About. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Built and shown in About; no signed GitHub release yet, so no real upgrade has run (saker-updates.md).<br>**macOS:** Uses macos-vX.Y.Z tags. |
| **Automatic updates**<br>Check at launch and hourly; notify, or download and install on close. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Checks at launch and hourly; notify-only by default or automatic download (saker-updates.md). Not yet run against a published release.<br>**Needs:** Signed updates |
| **Return to Release**<br>Move from a development build back to the stable release, with a profile backup. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Built with a profile backup step (saker-updates.md, saker-feature-changelog.md); not exercised with a published release.<br>**Needs:** Release and Development channels |
| **Signed updates**<br>Saker installs only updates whose manifest is signed by the project. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Signed manifest verification built; unsigned manifests are refused; no signed release published yet (saker-updates.md). |

## Media

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Codec: H.264**<br>Play H.264 video. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Media Foundation playback; progressive video and public YouTube play (windows-media-and-auth.md, project-status.md).<br>**macOS:** WebKit reports support (canPlayType probably, Media Source true); playback not yet tested (test record 2026-11-29-m7-capabilities.md).<br>**Licensing:** Decoded by the OS (Media Foundation, VideoToolbox); Saker ships no H.264 decoder. |
| **Codec: HEVC (H.265)**<br>Play HEVC video. | Shared | ❔ Unknown | 🟡 Partial | Should | **Windows:** Media Foundation reports support in a native probe; playback not tested; needs the Windows HEVC extension (windows-media-and-auth.md).<br>**macOS:** WebKit reports support (canPlayType probably, Media Source true); playback not yet tested (test record 2026-11-29-m7-capabilities.md).<br>**Licensing:** Windows decodes HEVC only with Microsoft's paid HEVC extension or hardware support. |
| **Codec: VP9**<br>Play VP9 video. | Shared | ❔ Unknown | 🟡 Partial | Must | **Windows:** Media Foundation reports support in a native probe; playback not tested (windows-media-and-auth.md).<br>**macOS:** WebKit reports support (canPlayType probably, Media Source true); playback not yet tested (test record 2026-11-29-m7-capabilities.md). |
| **Codec: AV1**<br>Play AV1 video. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Media Foundation reports support in a native probe; playback not tested; needs the Windows AV1 extension (windows-media-and-auth.md).<br>**macOS:** Not reported by the system WebKit on the test Mac, which has no AV1 decoder (test record 2026-11-29-m7-capabilities.md). |
| **Codec: AAC**<br>Play AAC audio. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** AAC append and playback pass in the MSE fixture (windows-media-and-auth.md, project-status.md).<br>**macOS:** WebKit reports support (canPlayType probably, Media Source true); playback not yet tested (test record 2026-11-29-m7-capabilities.md). |
| **Codec: Opus**<br>Play Opus audio. | Shared | ❔ Unknown | 🟡 Partial | Must | **Windows:** Media Foundation reports support in a native probe; playback not tested (windows-media-and-auth.md).<br>**macOS:** WebKit reports support (canPlayType probably, Media Source true); playback not yet tested (test record 2026-11-29-m7-capabilities.md). |
| **Hardware video decoding**<br>Decode video on the GPU to save power. | Shared | ❔ Unknown | 🗓️ Planned | Must | **Windows:** Not measured. |
| **Media Source Extensions**<br>Adaptive streaming used by YouTube and most video sites. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Enabled in the current engine; the MSE fixture passes sourceopen, append and play (project-status.md, windows-media-and-auth.md). Broad site playback not accepted.<br>**macOS:** MediaSource and ManagedMediaSource present and accept the main codecs (test record 2026-11-29-m7-capabilities.md); streaming playback not yet tested. |
| **Encrypted Media Extensions**<br>The web API that protected streaming services use. | Shared | 🗓️ Planned | 🟡 Partial | Should | **Windows:** Encrypted media is disabled in the engine build (windows-media-and-auth.md).<br>**macOS:** FairPlay key system access granted (test record 2026-11-29-m7-capabilities.md); protected playback not yet tested. |
| **DRM: Widevine**<br>Play Widevine-protected streams (Netflix, Disney+, Spotify and others on Chromium and Firefox). | Shared | ➖ Not applicable | ➖ Not applicable | Later | **Windows:** Not available to a self-built WebKit without a licence from Google (windows-media-and-auth.md).<br>**macOS:** The system WebKit uses FairPlay, not Widevine.<br>**Licensing:** Widevine needs a Google licence and a signed CDM; not available to independent WebKit builds. |
| **DRM: FairPlay**<br>Play FairPlay-protected streams. | macOS only<br>pairs with DRM: PlayReady | ➖ Not applicable | 🟡 Partial | Should | **Windows:** FairPlay is Apple-only.<br>**macOS:** com.apple.fps key system access granted (test record 2026-11-29-m7-capabilities.md); protected playback not yet tested.<br>**Licensing:** Provided by Apple with the system WebKit; no separate licence for the browser.<br>**Needs:** Encrypted Media Extensions |
| **DRM: PlayReady**<br>Play PlayReady-protected streams through Windows. | Windows only<br>pairs with DRM: FairPlay | 🗓️ Planned | ➖ Not applicable | Later | **Windows:** No PlayReady integration (windows-media-and-auth.md).<br>**Licensing:** Uses Windows' built-in PlayReady through Media Foundation; services decide whether to accept a non-Edge browser.<br>**Needs:** Encrypted Media Extensions |
| **Captions and subtitles**<br>Show captions on video, following system caption style settings. | Shared | ❔ Unknown | 🗓️ Planned | Must | **Windows:** Not measured. |
| **Autoplay control**<br>Block video with sound from playing on its own, per site. | Shared | ❔ Unknown | ✅ Done | Should | **Windows:** No autoplay policy setting documented; not measured.<br>**macOS:** Media with sound waits for a click by default, muted autoplay works; switch in Settings (test record 2026-11-29-m7-capabilities.md). |
| **Fullscreen**<br>Browser fullscreen and page (video) fullscreen. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** Browser and page fullscreen work; fullscreen inside a cross-process frame painted white in testing (implemented-capabilities.md B26, project-status.md).<br>**macOS:** Window full screen (macOS) and page element full screen with Escape to leave (test record 2026-11-29-m6-system-integration.md). |
| **Picture-in-picture**<br>Keep a video playing in a floating window with controls and a return-to-tab button. | Shared | ✅ Done | 🟡 Partial | Should | **Windows:** Floating resizable player with controls and Back to tab (picture-in-picture.md, saker-feature-changelog.md). Dragging, high-DPI and background-tab cases not yet tested.<br>**macOS:** Websites' picture-in-picture requests open the system's floating player; leaving it with the video still playing selects the video's tab and window; a tab in picture in picture never sleeps. The player's own return and close buttons were not clicked in testing (test record 2026-11-30-m11-pip-and-branding.md).<br>**Differences:** macOS: uses the system's picture-in-picture window and its controls (play/pause, return, close) rather than a player of Saker's own. The system WebKit enables it only through a private preference, so a future macOS could remove it. |
| **Background audio and media keys**<br>Keep audio playing in the background, controlled by keyboard media keys and the system media overlay. | Shared | 🗓️ Planned | 🟡 Partial | Should | **Windows:** No system media controls integration documented.<br>**macOS:** WebKit makes Saker the system's Now Playing app with the page's title and duration (also in the sandbox) and supports the Media Session API; a pause command reached the page in a probe; audio keeps playing in background tabs. Pressing the media keys in Saker itself not yet checked (test record 2026-11-30-m16-access-import-media.md). |
| **Web Audio**<br>The Web Audio API for games, music and calls. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** Enabled in the current engine with WASAPI output; the API starts, audible output not yet accepted (windows-media-and-auth.md, project-status.md).<br>**macOS:** AudioContext runs (test record 2026-11-29-m7-capabilities.md). |

## Web platform

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **WebRTC**<br>Video calls and real-time connections in the browser. | Shared | 🗓️ Planned | 🟡 Partial | Must | **Windows:** Not enabled; Windows libwebrtc prerequisite in progress (windows-media-and-auth.md).<br>**macOS:** RTCPeerConnection present (test record 2026-11-29-m7-capabilities.md); camera and microphone go through the per-site prompt (test record 2026-11-29-m9-site-permissions.md). A call not yet tested.<br>**Needs:** Camera and microphone |
| **Camera and microphone**<br>Websites can use your camera and microphone, with permission. | Shared | 🗓️ Planned | 🟡 Partial | Must | **Windows:** MediaStream is disabled; a camera reader is in source (windows-media-and-auth.md).<br>**macOS:** Per-site prompt (Allow once, Block, Not now, Remember for this site) after macOS grants the app access; Block and remembered Block tested (test record 2026-11-29-m9-site-permissions.md). Granting and the microphone not yet tested. |
| **Screen sharing**<br>Share a window or screen in a call. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** Backlog item (functionality-backlog.md).<br>**macOS:** getDisplayMedia is absent in Saker so far (test record 2026-11-29-m7-capabilities.md).<br>**Needs:** WebRTC |
| **WebGL**<br>3D graphics in web pages. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** WebGL renders in app checks (project-status.md, windows-renderer-sandbox.md); conformance not run.<br>**macOS:** WebGL and WebGL2 contexts created (test record 2026-11-29-m7-capabilities.md). |
| **WebGPU**<br>Modern GPU graphics and compute in web pages. | Shared | ❔ Unknown | 🟡 Partial | Later | **Windows:** Not measured.<br>**macOS:** WebGPU adapter obtained (test record 2026-11-29-m7-capabilities.md); rendering not yet tested. |
| **WebAuthn and passkeys**<br>Sign in with passkeys, Windows Hello, Touch ID or a security key. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Enabled in the current engine through Windows webauthn.dll; no full sign-in ceremony accepted yet (windows-media-and-auth.md, project-status.md).<br>**macOS:** WebAuthn API present; sign-in with a passkey not yet tested (test record 2026-11-29-m7-capabilities.md). |
| **Service workers**<br>Offline support and background work for web apps. | Shared | 🗓️ Planned | 🟡 Partial | Must | **Windows:** Kept off in the current engine configuration (project-status.md). Dedicated workers pass WPT (web-platform-tests.md).<br>**macOS:** A service worker registers on a secure local origin (test record 2026-11-29-m7-capabilities.md); offline and fetch handling not yet tested. |
| **Web push notifications**<br>Websites can send notifications when they are closed, with permission. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **macOS:** The Push API is not exposed to Saker's web views (test record 2026-11-29-m7-capabilities.md).<br>**Needs:** Service workers, System notifications |
| **Web notifications**<br>Websites can show notifications while open, with permission. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Notification permission is wired through site permissions (site-information-permissions.md); system toasts not documented. |
| **Installable web apps**<br>Install a website as an app with its own window. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** Feasibility project (functionality-backlog.md O08).<br>**macOS:** Add to Dock.<br>**Needs:** Service workers |
| **Storage quotas and persistence**<br>Websites get fair storage space, and can ask to keep it. | Shared | ❔ Unknown | 🟡 Partial | Should | **Windows:** Not measured.<br>**macOS:** storage.estimate reports about 19 GB; persist() returns false (test record 2026-11-29-m7-capabilities.md). |
| **Geolocation**<br>Websites can ask for your location. | Shared | 🟡 Partial | ➖ Not applicable | Should | **Windows:** Windows Geolocator starts only after the site permission is granted (site-information-permissions.md); in alpha validation.<br>**macOS:** The system WebKit refuses location requests in apps on macOS; granting needs private API (test record 2026-11-29-m9-site-permissions.md).<br>**Differences:** macOS: websites cannot get the location, because the system WebKit offers no public way for a browser app to allow it.<br>**Privacy:** Location is requested from the OS only after the user allows the site. |
| **Clipboard API**<br>Websites can copy and paste, with your permission for reading. | Shared | ❔ Unknown | 🟡 Partial | Should | **Windows:** Not measured.<br>**macOS:** Clipboard API present (test record 2026-11-29-m7-capabilities.md). |
| **Gamepad**<br>Use game controllers in web games. | Shared | ❔ Unknown | 🟡 Partial | Later | **Windows:** Not measured.<br>**macOS:** Gamepad API present (test record 2026-11-29-m7-capabilities.md). |
| **File system access (origin private)**<br>Web apps can store files in a private sandboxed file system. | Shared | ❔ Unknown | ✅ Done | Later | **Windows:** Not measured.<br>**macOS:** Origin private file system write and read back (test record 2026-11-29-m7-capabilities.md).<br>**Differences:** WebKit implements the origin private file system but not the showOpenFilePicker/showSaveFilePicker pickers. |
| **WebUSB, Web Bluetooth and Web Serial**<br>Websites talking directly to USB, Bluetooth and serial devices. | Shared | ➖ Not applicable | ➖ Not applicable | Later | **Windows:** Not implemented in WebKit.<br>**macOS:** Not implemented in WebKit. |
| **Fonts and colour emoji**<br>System fonts, web fonts and colour emoji render correctly. | Shared | ❔ Unknown | ✅ Done | Must | **Windows:** Web fonts render in app checks (project-status.md); colour emoji not measured.<br>**macOS:** System fonts and colour emoji (test record 2026-11-29-m7-capabilities.md). |
| **HDR video and images**<br>Show HDR content on HDR displays. | Shared | ❔ Unknown | 🗓️ Planned | Later | **Windows:** Not measured. |
| **Light and dark websites**<br>Websites follow the system light or dark setting (prefers-color-scheme). | Shared | ❔ Unknown | ✅ Done | Must | **Windows:** Native form controls draw light and dark (website-controls.md); prefers-color-scheme not measured.<br>**macOS:** Pages follow the system light or dark appearance (test record 2026-11-28-m1-browser-shell.md). |
| **Dedicated workers**<br>Websites can run scripts in background threads. | Shared | ✅ Done | ✅ Done | Must | **Windows:** 17 worker test URLs, 98/98 subtests pass (web-platform-tests.md).<br>**macOS:** A dedicated worker ran and replied (test record 2026-11-29-m7-capabilities.md). |

## Operating system integration

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Default browser**<br>Set Saker as the default browser, and open links from other apps. | Shared | 🗓️ Planned | 🟡 Partial | Must | **macOS:** Saker declares http/https and opens links from other apps as tabs; Settings offers Make Saker the Default Browser (test record 2026-11-29-m6-system-integration.md). The button itself was not exercised. |
| **Protocol and file handlers**<br>Open web links and HTML and PDF files in Saker, and hand mailto and other links to the right app. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Outgoing external-protocol handoff with control (implemented-capabilities.md B15); registering Saker as a handler is not built.<br>**macOS:** Opens web links and HTML files from other apps; hands mailto: and other links to their app after confirmation, only for clicked or typed links (test record 2026-11-29-m6-system-integration.md). PDF files are not declared yet.<br>**Needs:** Default browser |
| **Taskbar jump list**<br>New window, new private window and recent sites from the taskbar. | Windows only<br>pairs with Dock menu | 🗓️ Planned | ➖ Not applicable | Should |  |
| **Dock menu**<br>New window and new private window from the Dock. | macOS only<br>pairs with Taskbar jump list | ➖ Not applicable | 🟡 Partial | Should | **macOS:** New Window and New Private Window in the Dock menu (test record 2026-11-29-m8-security-and-resilience.md); not yet clicked in testing. |
| **System notifications**<br>Website and extension notifications appear in the system notification centre. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** Extension notifications are shown inside the browser today (implemented-capabilities.md E04). |
| **Share**<br>Share a page through the system share sheet. | Shared | 🗓️ Planned | 🗓️ Planned | Later |  |
| **Windows Hello and Touch ID**<br>Use the system's biometric sign-in for passkeys and for protecting saved data. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** Windows Hello reaches websites through WebAuthn (web.webauthn); no other use yet.<br>**Needs:** WebAuthn and passkeys |
| **System spellcheck**<br>Spelling suggestions in text fields from the system spellchecker. | Shared | 🗓️ Planned | ✅ Done | Must | **Windows:** Disabled in the current WebKit build; Windows hooks are stubs (browser-import.md).<br>**macOS:** Check Spelling While Typing on by default, with Edit › Spelling and Grammar (test record 2026-11-29-m8-security-and-resilience.md). |
| **Dictation**<br>Speak into text fields with system dictation or voice typing. | Shared | ❔ Unknown | 🗓️ Planned | Later | **Windows:** Windows voice typing not tested. |
| **Power-aware scheduling**<br>Saker uses less power on battery and when idle. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Idle shell polling stops; Windows power notifications and EcoQoS diagnostics (performance-and-power.md). Battery life not measured.<br>**macOS:** App Nap and Low Power Mode. |
| **Handoff and Continuity**<br>Continue a page on another Apple device. | macOS only | ➖ Not applicable | 🗓️ Planned | Later |  |

## Built-in tools

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **PDF viewer**<br>Read PDFs in a tab. | Shared | 🗓️ Planned | ✅ Done | Must | **Windows:** No built-in viewer (the engine has no PDF plugin); PDFs download and can open in the system PDF app (documents-and-printing.md).<br>**macOS:** PDFs open in WebKit's PDF view with zoom and download (test record 2026-11-29-m7-capabilities.md). |
| **Reader mode**<br>Show an article without clutter. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** Backlog item (functionality-backlog.md O01). |
| **Page translation**<br>Translate a page into your language. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** Feasibility project (functionality-backlog.md O08).<br>**macOS:** The system Translation framework can translate on device.<br>**Privacy:** Prefer on-device translation; never send pages to a service without asking. |
| **Page screenshots**<br>Capture the visible page or the whole page. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** Screenshot capture exists only for feedback reports (saker-feedback.md). |
| **Vertical tabs**<br>Show tabs in a list down the side of the window. | Shared | 🗓️ Planned | 🗓️ Planned | Later |  |
| **Split view**<br>Show two tabs side by side in one window. | Shared | 🗓️ Planned | 🗓️ Planned | Later |  |
| **Sidebar**<br>A side panel for bookmarks, history, Reading List and extensions. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** No sidebar UI (gap-analysis.md). |
| **Search engine choice**<br>Choose a search engine at first launch, and add custom ones. | Shared | ✅ Done | 🟡 Partial | Must | **Windows:** Choice in first-launch setup and Settings, plus custom engines (first-launch-setup.md, custom-search-engines.md).<br>**macOS:** Choice at first launch and in Settings: none, DuckDuckGo, Google, Bing, Brave Search (test record 2026-11-29-m4-settings-and-data.md). Custom search engines are not built. |
| **Search suggestion privacy**<br>Search suggestions from the provider are off unless you turn them on. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Local suggestions only are documented (implemented-capabilities.md B17); provider suggestions not documented.<br>**Privacy:** Typing in the address bar must not reach a search provider without consent. |

## Sync

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **End-to-end encrypted sync**<br>Sync bookmarks, history, open tabs and settings between devices, encrypted so only you can read them. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** Feasibility project (functionality-backlog.md O08); extension storage.sync is local only (gap-analysis.md).<br>**Privacy:** Keys stay on the user's devices; the server stores ciphertext only. |
| **Sync between Windows and macOS**<br>The same sync account works on both platforms. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Needs:** End-to-end encrypted sync |

## Languages

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Interface translations**<br>Saker's own interface in your language. | Shared | 🗓️ Planned | 🗓️ Planned | Should |  |
| **Right-to-left layout**<br>Interface and pages work in Arabic, Hebrew and other right-to-left languages. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Not measured. |
| **Input methods (IME)**<br>Type Chinese, Japanese, Korean and other languages with system input methods. | Shared | ❔ Unknown | 🗓️ Planned | Must | **Windows:** Listed as unfinished acceptance work (functionality-backlog.md F33, next-milestones.md). |
| **Spellcheck languages**<br>Check spelling in several languages. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Needs:** System spellcheck |

## Accessibility

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Keyboard access**<br>Reach every control with the keyboard, with visible focus. | Shared | 🟡 Partial | 🟡 Partial | Must | **Windows:** Keyboard shortcuts exist; complete Tab/F6 focus order is unfinished (implemented-capabilities.md B03, functionality-backlog.md F33).<br>**macOS:** Every toolbar control is also in a menu with shortcuts (downloads, connection information, tab search, extensions); sheets answer Return and Escape. Tab-key order with macOS Full Keyboard Access not yet walked through (test record 2026-11-30-m16-access-import-media.md). |
| **Screen readers**<br>Narrator, NVDA, JAWS and VoiceOver can read the interface and pages. | Shared | ❔ Unknown | 🟡 Partial | Must | **Windows:** Narrator page semantics not verified (functionality-backlog.md F33, next-milestones.md).<br>**macOS:** Every window's controls were checked for VoiceOver names and fixed where several looked alike (Remove, Options, private-window switches); setup steps and address suggestions are announced. Not yet checked by listening with VoiceOver itself (test record 2026-11-30-m16-access-import-media.md). |
| **High contrast and text size**<br>The interface follows contrast themes and larger text settings. | Shared | ❔ Unknown | 🗓️ Planned | Must | **Windows:** Not verified (functionality-backlog.md F33).<br>**macOS:** Increase Contrast and Dynamic Type equivalents. |

## Reliability

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Renderer crash recovery**<br>A crashed page shows a message and reloads; other tabs keep working. | Shared | ✅ Done | ✅ Done | Must | **Windows:** Renderer failure and reload recovery (implemented-capabilities.md B11).<br>**macOS:** A crashed page shows Page renderer stopped with Reload page, keeping its address (test record 2026-11-29-m5-tabs-and-windows.md). |
| **Crash and session recovery**<br>After Saker or Windows crashes, your tabs come back. | Shared | 🟡 Partial | ✅ Done | Must | **Windows:** Session metadata restores at startup; damaged profile files are set aside (implemented-capabilities.md B21, profile-storage.md). Recovery after a hard crash not measured.<br>**macOS:** The session is saved continuously; after a forced kill, windows and tabs came back (test record 2026-11-29-m8-security-and-resilience.md). |
| **Extension fault isolation**<br>A broken or damaged extension is turned off on its own without taking down the browser. | Windows only | ✅ Done | ➖ Not applicable | Must | **Windows:** A locked or damaged package takes only its own extension out (project-status.md, extension-verified-reads-design.md).<br>**macOS:** The system manages Safari web extensions. |
| **Hang detection**<br>Detect an unresponsive page and offer to stop it. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Not measured. |
| **Memory pressure handling**<br>Free memory when the system runs low, starting with background tabs. | Shared | 🗓️ Planned | 🗓️ Planned | Should | **Windows:** Depends on automatic tab sleeping (performance-and-power.md).<br>**Needs:** Sleeping tabs |

## Management

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Group Policy**<br>Administrators set Saker's settings through Group Policy and Intune. | Windows only<br>pairs with Configuration profiles | 🗓️ Planned | ➖ Not applicable | Later |  |
| **Configuration profiles**<br>Administrators set Saker's settings through macOS configuration profiles and MDM. | macOS only<br>pairs with Group Policy | ➖ Not applicable | 🗓️ Planned | Later |  |
| **Managed extensions**<br>Administrators can install, allow or block extensions. | Shared | 🗓️ Planned | 🗓️ Planned | Later |  |
| **Managed extension storage**<br>Administrators can configure extensions through storage.managed. | Shared | 🗓️ Planned | 🗓️ Planned | Later | **Windows:** The API exists but no policy source is configured, so it is always empty (gap-analysis.md). |

## Distribution

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **MSI installer**<br>Install, upgrade and uninstall with a Windows Installer package. | Windows only<br>pairs with Signed and notarised DMG | ✅ Done | ➖ Not applicable | Must | **Windows:** x64 MSI install, close and uninstall pass (saker-packaging.md, windows-renderer-sandbox.md). |
| **Signed Windows installer**<br>The installer and app carry an Authenticode signature. | Windows only<br>pairs with Signed and notarised DMG | 🗓️ Planned | ➖ Not applicable | Must | **Windows:** The alpha MSI is unsigned; updates are protected by the signed manifest instead (saker-packaging.md, saker-updates.md). |
| **Signed and notarised DMG**<br>A disk image signed with a Developer ID and notarised by Apple. | macOS only<br>pairs with MSI installer | ➖ Not applicable | 🗓️ Planned | Must |  |
| **Windows x64 and ARM64**<br>Native builds for x64 and ARM64 PCs. | Windows only<br>pairs with Apple Silicon and Intel | 🟡 Partial | ➖ Not applicable | Must | **Windows:** x64 only; native ARM64 is unbuilt, and x64 emulation on ARM is not validated (saker-arm64-packaging.md). |
| **Apple Silicon and Intel**<br>A universal app for Apple Silicon and Intel Macs. | macOS only<br>pairs with Windows x64 and ARM64 | ➖ Not applicable | ➖ Not applicable | Must | **macOS:** Apple Silicon only: Saker needs macOS 27, which does not run on Intel Macs. |
| **Minimum OS version**<br>The oldest operating system version Saker supports. | Shared | ✅ Done | 🗓️ Planned | Must | **Windows:** Windows 11 (saker-feature-changelog.md).<br>**macOS:** macOS 27; the system WebKit version follows the OS.<br>**Differences:** On macOS the minimum OS also fixes the oldest WebKit Saker runs on. |

## Quality targets

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Web Platform Tests pass rate**<br>Track the share of Web Platform Tests that pass. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Selected subsets only, for example 44 URLs with 1743/1743 subtests passing; no whole-suite rate (web-platform-tests.md).<br>**Test:** https://wpt.fyi/ |
| **Speedometer**<br>Responsiveness benchmark score. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Speedometer 3.1 about 21.0 against Edge 28.0 on the same machine; about 25% behind (performance-and-power.md).<br>**Test:** https://browserbench.org/Speedometer3.1/ |
| **JetStream**<br>JavaScript and WebAssembly benchmark score. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Not measured.<br>**Test:** https://browserbench.org/JetStream/ |
| **MotionMark**<br>Graphics benchmark score. | Shared | ❔ Unknown | 🗓️ Planned | Should | **Windows:** Not measured.<br>**Test:** https://browserbench.org/MotionMark/ |
| **Startup time**<br>Time from launch to a usable window. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Measured in focused runs (about 1.1 s warm relaunch); a slow first acquisition after a long gap is open (startup-responsiveness.md, project-status.md). |
| **Idle memory and CPU**<br>Memory and CPU used with tabs open and nothing happening. | Shared | 🟡 Partial | 🗓️ Planned | Must | **Windows:** Exploratory: about 121 MiB private working set with one tab, 322 MiB and 1.2% of a core with ten tabs, above the 1% CPU target (project-status.md, performance-and-power.md). |

## Developer

| Feature | Scope | Windows | macOS | Priority | Notes |
| --- | --- | --- | --- | --- | --- |
| **Web Inspector**<br>Inspect elements, styles and the box model with F12 or Inspect Element. | Shared | ✅ Done | 🟡 Partial | Must | **Windows:** F12 and Inspect Element work in the installed build (page-tools.md).<br>**macOS:** Pages can be inspected from Safari’s Develop menu when allowed in Settings (off by default) (test record 2026-11-29-m6-system-integration.md). Attaching from Safari not yet checked.<br>**Differences:** macOS: the system WebKit has no public in-app inspector, so Web Inspector runs from Safari’s Develop menu instead of F12 or Inspect Element. |
| **View source**<br>Show a page's source. | Shared | ✅ Done | ✅ Done | Should | **Windows:** Page source (implemented-capabilities.md B25).<br>**macOS:** View › View Source shows the original HTML from WebKit’s web archive (test record 2026-11-29-m6-system-integration.md). |
| **Send feedback**<br>Send a report, with an optional screenshot you can preview, to the developers. | Shared | 🟡 Partial | 🗓️ Planned | Should | **Windows:** Off until a development server is configured; never sent automatically (saker-feedback.md). No public feedback route yet. |
| **WebDriver automation**<br>Drive Saker from test tools through WebDriver. | Shared | 🟡 Partial | 🗓️ Planned | Later | **Windows:** Used internally to run Web Platform Tests (web-platform-tests.md); not a supported user feature. |
