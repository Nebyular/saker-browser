# m31: more setup suggestions, App Store and Firefox Add-ons links (2026-12-05)

## Research

Candidates were looked up with Apple's App Store search and lookup services (US store, 2026-12-05). Each one added
is a Safari **web** extension (Saker can't run Safari content blockers), updated in 2024–2026, from its own developer:

| Step | Added |
| --- | --- |
| Passwords | Dashlane 517914548, LastPass for Safari 6504626762, Keeper 414781829, NordPass 6443917910, RoboForm 1464513335 |
| Everyday: privacy and annoyances | Super Agent 1568262835, Consent-O-Matic 1606897889, StopTheMadness Pro 6471380298 (paid) |
| Everyday: video and social | Vinegar 1591303229 (paid), Sink It for Reddit 6449873635 |
| Everyday: writing and language | Grammarly 1462114288, Immersive Translate 6447957425 |
| Everyday: reading and saving | Save to Raindrop.io 1549370672, Save to Reader 1640236961, Obsidian Web Clipper 6720708363, Wayback Machine 1472432422 |
| Everyday: customising websites | Noir 1592917505 (paid), Userscripts 1463298887, Tampermonkey 6738342400 (paid) |

Already listed: 1Password, Bitwarden, Proton Pass, uBlock Origin Lite, Ghostery, SponsorBlock and Dark Reader (both
now marked paid).

Left out:
- Content blockers: AdGuard, AdBlock Pro, Adblock Plus, 1Blocker, Wipr, Hush, Magic Lasso, wBlock.
- Enpass and Strongbox, which need their own app.
- PayPal Honey (affiliate concerns) and low-rated Return YouTube Dislike ports.

The general link is Apple's App Store story "The best Safari extensions" (`macappstore://apps.apple.com/story/id1377753262`).
The App Store has no Safari Extensions category (it isn't among the Mac App Store genres).

## Checks

- `SetupCatalogTests` passed:
  - 27 entries, each App Store ID once.
  - Every entry's name lands on the setup step it is suggested on.
  - Everyday entries have headings.
  - Both store links are as expected.
- In the app (debug build), in Saker › Set Up Saker…:
  - The passwords step lists the new managers.
  - The ad-blocking step hides uBlock Origin Lite because it's installed.
  - The everyday step shows the headings and "· Paid", and hides the installed Userscripts and SponsorBlock.
  - **More Safari Extensions…** opened the App Store at "The best Safari extensions".
  - **Firefox Add-ons…** opened addons.mozilla.org/firefox/extensions in a new tab.
  - **View in App Store** for Noir opened Noir's page.
  - The wizard was finished with the existing choices (Bing, restore tabs).
- Settings › Extensions: the new **Find in the App Store** button opened the same App Store page.

Not checked: installing any of the new extensions in Saker. How well each one works depends on whether it needs its
own app, as the wizard says.
