# Milestone 29 test record: checks with system settings, extension sidebars, keywords and themes

- Date: 2026-12-04
- Build: branch `m29-checks-addon-ui`, Debug, built with Xcode. macOS 27.2.1, Apple Silicon (a MacBook).
- Method: the running app with full control of the Mac (approved once by the user), system settings changed for each
  check and restored afterwards; unit tests (78 pass).

## Checks with system settings

Settings before: Increase contrast off, Keyboard navigation off, Low Power Mode Never, captions "Transparent
Background", input sources Australian only with the Input menu hidden. All were restored afterwards.

| Area | Check | Result |
| --- | --- | --- |
| VoiceOver | Turned on and off (⌘F5) | Not verified: VoiceOver's caption panel is hidden from the automation, so what it speaks could not be read; names were checked through the accessibility tree before (m16) |
| Keyboard navigation | With Keyboard navigation on, Tab from the address bar reaches the extensions menu, each extension button, Bookmark, Downloads, Reload and the profile badge, each with a focus ring | Pass |
| | Tabs in the tab strip were not reached (they used a tap gesture); they are now focusable and Space or Return selects one | Fixed, not yet re-checked with the setting on |
| Increase Contrast | With it on, the selected tab gets a strong outline and toolbar controls their borders | Pass |
| Captions | WebVTT cue in the default style, then larger with System Settings › Accessibility › Captions › Large Text (after reloading the page) | Pass |
| Input method | Japanese (Romaji): "nihongo" in the address bar composes 日本語 with live conversion; Return commits it without searching | Pass |
| | "toukyou" in a page's text field composes 東京 with the candidate list below the field; Return commits it | Pass |
| Camera and microphone | A local page asking for both: macOS asked once (the user allowed Saker), then Saker's own prompt (Not now default); Allow once gave live 640×480 video and live audio | Pass |
| Leave-page warning | Typing a new address over a page with unsaved changes shows "Leave this page?" (left over from m25) | Pass |
| 1Password | After its package was prepared again in m28: unlocks through the app and autofill works (checked by the user; it offered only the password on the page tried) | Pass |
| Low Power Mode | Battery › Low Power Mode set to Always (an app reading `isLowPowerModeEnabled` saw true); a tab left in the background at 22:37 showed the sleep icon by 22:43, with "Put unused tabs to sleep" at 60 minutes; set back to Never | Pass |
| Keyboard navigation, after the fix | With the setting on, Tab now reaches the tabs in the tab strip (focus ring on the first tab) | Pass |

## Extension sidebars, address-bar keywords and themes

A test add-on ("Saker UI check": sidebar_action, omnibox keyword `uic`, theme permission) installed with Add from File…
and removed afterwards.

| Check | Result |
| --- | --- |
| Review | "Browser permissions: storage, tabs, theme" | Pass |
| `uic theme` in the address bar | Went to the add-on (omnibox.onInputEntered, "currentTab"), not to search; its theme.update coloured the tab strip and toolbar purple and the selected tab amber with black text | Pass |
| `uic sidebar` | sidebarAction.open showed the add-on's page in a 320-point sidebar on the left with its title and a close button | Pass |
| Sidebar page | Has extension APIs: tabs.query (6 tabs; Saker's website access prompt appeared because the add-on asked for no sites, answered Don't Allow), storage, theme.getCurrent (6 colours), sidebarAction.getPanel | Pass |
| `uic reset` | theme.reset restored Saker's colours | Pass |
| View › Sidebar | Lists "UI check sidebar" and Close Sidebar; Close Sidebar closes it | Pass |
| Unit tests | Theme colours: #rgb, #rrggbb, #rrggbbaa, rgb()/rgba(), [r, g, b], names; a theme without colours is refused | Pass |

## Not verified

- Listening with VoiceOver (its captions are hidden from the automation).
- A Safari export (Safari can only be viewed, not controlled, by the automation).
- Suggestions from omnibox.onInputChanged (Saker does not show them yet); theme images; per-window themes (a theme
  applies to all windows); sidePanel.setPanelBehavior opening the panel from the toolbar button.
