# Firefox add-on compatibility on macOS

- Date: 2026-12-04. Saker for macOS on macOS 27.2.1 (system WebKit 22625.2.8.11.9).
- How it was measured:
  1. `SakerTests/ExtensionAPISurfaceTests` (opt-in, `TEST_RUNNER_SAKER_EXT_SURFACE=1`) loads a probe extension that asks
     for every permission and lists each `browser.<namespace>` and member WebKit gives an extension page.
  2. The 50 most used extensions on addons.mozilla.org (by daily users, 4 December 2026) were downloaded, checked
     against Mozilla's SHA-256 and read (not run). Every `browser.x.y` / `chrome.x.y` their scripts mention was compared
     with that list. A mention is not proof of use: some are feature checks or fallbacks.
  3. Two were installed through Add to Saker and tried.

## What WebKit gives an extension

Namespaces: `action`, `alarms`, `browserAction`, `commands`, `contentScripts`, `contextMenus`, `cookies`, `declarativeNetRequest`, `dom`, `extension`, `i18n`, `management`, `menus`, `pageAction`, `permissions`, `runtime`, `scripting`, `storage`, `tabs`, `webNavigation`, `webRequest`, `windows`, plus `browserAction`/`pageAction` (manifest version 2) or `action` (version 3).

Permissions WebKit does not recognise: `bookmarks`, `browsingData`, `clipboardRead`, `contextualIdentities`, `dns`,
`downloads`, `find`, `geolocation`, `history`, `identity`, `idle`, `management`, `pageCapture`, `privacy`, `proxy`,
`search`, `sessions`, `tabHide`, `theme`, `topSites`, `webRequestBlocking`, `webRequestFilterResponse`. There is no
sidebar, devtools page or omnibox even when the manifest declares one.

**Blocking webRequest:** WebKit accepts a listener registered with `"blocking"` (no error), but the add-on cannot change
or cancel requests with it: ClearURLs, installed in Saker, left `utm_source`, `utm_medium` and `fbclid` in the address.
31 of the 50 ask for `webRequestBlocking`. Request blocking works only through `declarativeNetRequest` (as uBlock
Origin Lite does).

## Update, milestone 28

Saker now answers, from its own data and features, for add-ons that ask for the matching permission themselves:
`bookmarks`, `history`, `sessions`, `topSites`, `downloads` (search, cancel, erase, show, open, resume, removeFile to
the Bin, and events), `management` (getAll, get, uninstallSelf), `browsingData`, `dns.resolve`, `identity`
(getRedirectURL, and launchWebAuthFlow in macOS's web sign-in sheet), `commands.update`/`reset`, the `webNavigation`
events onHistoryStateUpdated, onReferenceFragmentUpdated and onCreatedNavigationTarget, `runtime.getContexts`,
`tabs.captureTab`, `pageAction.show`/`hide` and `getUserSettings`. Notifications, idle and downloads no longer need the
add-on to ask for native messaging. Of the 50 most used add-ons, those using an API Saker cannot give went from 41 to
28 (test record 2026-12-04-m28-addon-gaps.md).

Milestone 29 added Saker interface for: sidebars (sidebar_action, side_panel; View › Sidebar), address-bar keywords
(omnibox; suggestions not shown yet) and themes (theme.update/reset/getCurrent and static themes, colours only)
(test record 2026-12-04-m29-checks-addon-ui.md).

Still missing: blocking webRequest and filterResponseData, proxy, containers (contextualIdentities), userScripts,
devtools panels, offscreen documents, and real privacy settings (they read as off).

## What Saker adds (`saker-shim.js`, added to every Firefox package)

- `runtime.getBrowserInfo`: Saker's name and version (never a Firefox version), as Saker for Windows answers.
- `management.getSelf`: from the add-on's own manifest.
- `storage.managed`: an empty area (no administrator policy).
- `contentScripts.register`: through `scripting.registerContentScripts` (needs the add-on's `scripting` permission;
  script and style files only).
- `notifications`, `idle` and `downloads` (download, onChanged): Saker's own services, for add-ons with the
  `nativeMessaging` permission (test record 2026-12-02-m21-extension-services.md).
- Other members an add-on uses that WebKit lacks read as stand-ins: events that never fire, `privacy` settings that
  read as off, and calls that fail with "not supported", so a missing API does not stop an add-on's other features.

Checked with the probe run through Saker's preparation: getBrowserInfo, management.getSelf, storage.managed and
contentScripts.register answer. `browserAction.setBadgeTextColor` does not (WebKit's `browserAction` object keeps no
added members); it is still missing on `browser`, though `chrome.browserAction` has it.

## Tried in Saker

| Add-on | Result |
| --- | --- |
| Dark Reader 4.9.136 | Works: a white page turned dark. |
| ClearURLs 1.28.0 | Installs and shows its button, but does not remove tracking parameters (needs blocking webRequest). |
| 1Password 8 | Works through native messaging (test records m20, m21). |

## The 50 most used, by what they use that Saker cannot give them

13 of the 50 use nothing detected as missing beyond what Saker adds; most of those still use blocking webRequest.

| Add-on | Users | MV | Blocking webRequest | Still missing after Saker's additions |
| --- | ---: | :-: | :-: | --- |
| uBlock Origin | 11,656,010 | 2 | yes | runtime.onUpdateAvailable, webNavigation.onCreatedNavigationTarget, webRequest.filterResponseData/handlerBehaviorChanged |
| Adblock Plus | 2,953,914 | 2 | yes | devtools page, devtools, management, notifications, webNavigation.onHistoryStateUpdated |
| Privacy Badger | 1,942,841 | 2 | yes | action.getUserSettings, browserAction.getUserSettings/setBadgeTextColor, privacy |
| AdGuard AdBlocker | 1,902,294 | 2 | yes | nothing detected |
| Video Download Helper | 1,883,053 | 3 |  | sidebar, browsingData, downloads, offscreen, sidePanel |
| AdBlock for Firefox | 1,469,136 | 2 | yes | devtools page, action.set, declarativeNetRequest.getDisabledRuleIds/updateStaticRules, devtools, idle, management, webNavigation.onHistoryStateUpdated |
| Dark Reader | 1,365,433 | 2 |  | commands.update, fontSettings, theme |
| Easy Screenshot | 1,277,549 | 2 |  | clipboard, downloads, notifications, tabs.captureTab |
| DuckDuckGo Search & Tracker Protection | 1,084,619 | 2 | yes | settings overrides, omnibox, devtools |
| AdBlocker Ultimate | 1,071,419 | 2 | yes | userScripts |
| Bitwarden Password Manager | 1,051,133 | 2 | yes | sidebar, offscreen, privacy, runtime.getContexts, sidePanel |
| Ghostery – Privacy Ad Blocker | 1,042,341 | 2 | yes | browsingData, management, offscreen, runtime.getContexts, webRequest.filterResponseData |
| Return YouTube Dislike | 865,241 | 2 |  | identity |
| Tampermonkey | 844,780 | 2 | yes | nothing detected |
| SponsorBlock - Skip Sponsorships on YouTube | 823,974 | 2 |  | nothing detected |
| Facebook Container | 734,710 | 2 | yes | browsingData, contextualIdentities, management |
| To Google Translate | 651,416 | 2 | yes | nothing detected |
| Enhancer for YouTube™ | 615,846 | 2 |  | nothing detected |
| IDM Integration Module | 592,249 | 2 | yes | contextMenus.onShown/refresh, downloads, management, webNavigation.onCreatedNavigationTarget/onHistoryStateUpdated, windows.onBoundsChanged |
| TWP - Translate Web Pages | 562,329 | 2 |  | page action, commands.update, pageAction.hide/show, runtime.onUpdateAvailable, theme, webNavigation.onCreatedNavigationTarget |
| AdBlocker for YouTube™ | 535,234 | 3 |  | nothing detected |
| Grammarly: AI Writing and Grammar Checker App | 520,145 | 2 |  | management, sidePanel |
| Malwarebytes Browser Guard | 519,200 | 3 | yes | declarativeNetRequest.getAvailableStaticRuleCount/updateStaticRules |
| ClearURLs | 507,205 | 2 | yes | browserAction.setBadgeTextColor, downloads, webNavigation.onHistoryStateUpdated |
| Browsec VPN | 482,418 | 2 | yes | browserAction.setBadgeTextColor, events, management, proxy, runtime.onSuspend |
| BetterTTV | 479,084 | 2 |  | nothing detected |
| Easy Youtube Video Downloader Express | 471,955 | 3 | yes | downloads, offscreen, runtime.getContexts |
| Search by Image | 467,162 | 2 | yes | notifications |
| Cisco Webex Extension | 455,914 | 2 |  | nothing detected |
| Capital One Shopping: Save Now | 448,055 | 2 | yes | management, tabs.queryAsync |
| Firefox Multi-Account Containers | 419,770 | 2 | yes | page action, bookmarks, browserAction.setBadgeTextColor, browsingData, commands.reset/update, contextualIdentities, history, management, proxy, tabs.group/ungroup |
| LastPass Password Manager | 379,933 | 2 | yes | omnibox, downloads, management, privacy |
| 1Password: Password Manager | 375,162 | 2 | yes | action.getUserSettings, browserAction.getUserSettings, commands.update, devtools, management, permissions.addHostAccessRequest/removeHostAccessRequest, privacy, runtime.onSuspend/requestUpdateCheck, webNavigation.onCreatedNavigationTarget |
| Kaspersky Protection 2021 | 345,283 | 2 | yes | nothing detected |
| SaveFrom.net helper all-in-1 / youtube downloader | 343,019 | 2 | yes | downloads |
| Norton Safe Web | 332,763 | 2 | yes | bookmarks, browsingData, contentSettings, downloads, history, management, notifications, proxy, search, topSites, webNavigation.onTabReplaced |
| MetaMask – Crypto Wallet | 320,080 | 2 | yes | runtime.getContexts, sidePanel |
| Grammar and Spell Checker - LanguageTool | 312,020 | 3 |  | nothing detected |
| NordVPN - a VPN proxy extension for Firefox | 311,667 | 3 | yes | dns, downloads, offscreen, privacy, proxy, runtime.getContexts, userAgent, windows.waitUntilHasWindows |
| Reddit Enhancement Suite | 291,011 | 2 |  | page action, downloads, history, identity, pageAction.hide/show |
| Keepa.com - Amazon Price Tracker | 280,838 | 3 |  | management |
| Firefox Relay | 254,400 | 2 |  | menus.getTargetElement/onShown/refresh |
| Simple Translate | 249,416 | 3 |  | nothing detected |
| Decentraleyes | 248,680 | 3 | yes | action.setBadgeTextColor, privacy |
| ESET Browser Privacy & Security | 245,437 | 3 |  | browsingData, management |
| I don't care about cookies | 240,856 | 2 | yes | notifications |
| NoScript Security Suite | 240,655 | 2 | yes | contextualIdentities, dns, runtime.onSyncMessage/sendSyncMessage, tabs.captureTab, webNavigation.onCreatedNavigationTarget, webRequest.filterResponseData/handlerBehaviorChanged |
| Ecosia — The search engine that plants trees 🌱 | 237,397 | 3 |  | settings overrides |
| Read Aloud: A Text to Speech Voice Reader | 229,100 | 2 | yes | nothing detected |
| Video Background Play Fix | 226,543 | 2 |  | nothing detected |

## The most common gaps

1. Blocking webRequest (31 of 50): WebKit has no public way to block or change requests from `webRequest`.
2. `management` beyond getSelf (`uninstallSelf`, `getAll`), `downloads` without native messaging, `privacy`,
   `browsingData`, `offscreen`, `sidePanel`/sidebar, `proxy`, `history`, `bookmarks`, `contextualIdentities`, devtools.
3. Members WebKit lacks in namespaces it has: `webNavigation.onCreatedNavigationTarget` and `onHistoryStateUpdated`,
   `runtime.getContexts`, `commands.update`, `tabs.captureTab`.

Several of these could be added by Saker as it added native messaging (for example `bookmarks`, `history` and
`downloads` for every add-on, `webNavigation.onHistoryStateUpdated`); blocking webRequest, `proxy` and containers
cannot, without private WebKit API.
