# Saker for macOS 0.1.1

Saker 0.1.0 will offer this update on its own. To install it fresh, download `Saker-macos-arm64.dmg` and drag Saker
to Applications.

## Security fixes

These come from a review of 0.1.0. Please update.

- The address bar only shows an address once that page has loaded, and hides user names and passwords in addresses.
- Extension updates can't quietly gain new permissions.
- An extension installed from a file can't take over another extension's data or permissions.
- Password manager helpers have to be signed by a known developer.
- Updates only install a newer, signed version.
- Downloads from private windows aren't listed in other windows or shown to extensions.
- Fill Address only fills fields you can see.
- Pages can't fake leaving picture in picture to bring Saker to the front.

## Sync

You can now sync a profile between your devices: favourites, Reading List, history, open tabs, saved addresses,
settings, and the profile's name and colour. Extensions you use are suggested on your other devices, but never
installed without you.

Sync goes through a server you run yourself, from
[saker-sync-server](https://github.com/Nebyular/saker-sync-server) (Linux, Docker or Windows). Everything is
encrypted with your passphrase before it leaves your device, so the server can't read it. Saker won't accept a
passphrase that's easy to guess, and can suggest one. If you lose the passphrase, your synced data can't be
recovered.

If you lose a device, remove it in Settings › Sync and change your passphrase so it can't read anything new.

Private windows never sync. Syncing with Saker for Windows isn't available yet.

## Other changes

- Error pages now show in the page, with what went wrong and a Try Again button, instead of a bar at the top.
- You can choose to visit a site with a certificate error, after a warning. This only applies to that site and
  certificate, and only until you quit.
- New toolbar order: Back, Forward, Reload, then the address bar. The star and zoom level are now inside the address
  bar.
- An Extensions menu, where you can pin extensions to the toolbar.
- A Favourites menu and a favourites bar (⇧⌘B). Bookmarks are now called Favourites everywhere.
- Choose what new windows and tabs open with, set a home page, and show a Home button.
- Choose whether to be asked where to save each download.
- Settings is split into more tabs and shows which profile you're changing.
- Each profile has a colour, and you can switch profiles from the toolbar.
- Click the padlock to see the site's certificate and encryption.
- Saker now shows up in the default browser list in System Settings.
- Right-click a link to open it in a new tab, window or private window.

## Known issues

- Some Firefox extensions don't fully work, because WebKit doesn't support everything they use.
- Saker can't tell when a site requires HTTPS (HSTS), so it still offers the certificate warning bypass on those
  sites.

Report problems with Help › Send Feedback or on [GitHub](https://github.com/Nebyular/saker-browser/issues).
