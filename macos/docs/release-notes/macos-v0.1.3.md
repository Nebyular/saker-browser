# Saker for macOS 0.1.3

This release adds tab groups and a new version of Saker Sync, and has many security and reliability fixes. We checked the
whole app and fixed what we found.

**If you're on 0.1.2, install this one by hand.** Automatic updates in 0.1.2 found new versions but never downloaded
them. Open Settings › Updates and click Download Update, or download `Saker-macos-arm64.dmg` and drag Saker to
Applications. After that, updates install on their own again.

## New

- Tab groups: put tabs in a group, give it a name and any colour, and fold it away when you don't need it. Right-click a tab
  to start one, or drag tabs into it.
- Pinned tabs can have a colour too.
- Sync carries pinned tabs and tab groups. Pin a tab on one device and it appears in the open window on the other,
  usually within a few seconds. Changes and closed tabs follow in the same way.
- Sync works with Saker 0.1.3 for Windows, with the same account.
- Sync installs extensions from addons.mozilla.org on your other devices, if they ask for no more than you allowed on the
  first one. Saker tells you when it has, and Settings › Sync turns this off. The extensions' own settings don't sync, and
  Safari extensions have to be installed on each Mac.
- About Saker lists the open-source projects Saker uses, with their licences and links.

## Before you use Sync with 0.1.3

Sync has a new version, which needs Saker Sync Server 0.1.1.

1. Back up the server, then update it.
2. Install Saker 0.1.3 on one Mac and choose Update Account in Settings › Sync. It asks for your passphrase.
3. Your other Macs are signed out. Update Saker on each one and sign in again.

Your bookmarks, history and other data stay on your Macs throughout.

## Changed

- Fill Address shows the details it will fill and asks first. Fields you can't see are left empty.
- Extensions: when an update asks for more access, Saker shows all of it before installing. Some extensions may ask you
  to review them again.
- An extension can open a sidebar or a downloaded file only after you click. One that keeps asking for the same thing has
  to wait.
- Pop-ups, downloads, notifications and links to other apps need a click on the page. A page that wants to save
  several files asks once.
- Messages from a page name the site. Ones from a background tab wait until you open that tab.
- Full screen shows the site's name and how to leave.
- Sync refuses weak passphrases it used to accept. If yours is one of them, Sync keeps working until you change it.
- If history was cleared on another device before this Mac started syncing, Sync asks before removing it here too.
- If the Sync passphrase was changed on another device, Saker asks you to confirm the change when you sign in again.
- In HTTPS-only mode, Saker asks before saving a file that isn't encrypted.
- Clearing history also clears recently closed tabs and saved Back lists.
- Saker uses your Mac's SOCKS proxy for FTP, and asks before connecting around a proxy it can't use.
- A profile can only be open in one copy of Saker at a time.

## Fixed

- Automatic updates download and install.
- A faulty extension could make Saker crash each time it opened.
- Removing an extension also removes the data it stored.
- A paused download never continues into a different file with the same name.
- Damaged bookmark files no longer freeze an import.
- Closing a tab stops its page straight away.
- The toolbar's buttons stay in view when several extensions are pinned.
- If this Mac's favourites, Reading List or settings file is damaged, Sync brings the data back from the server. Before, it
  could delete it from your other devices.
- Sync handles wrong clocks and unreliable servers better, and you can turn it off while it's syncing.

## Security

- A page can't make the address bar show another site's address.
- A sign-in box from one site no longer appears over another site's page.
- Pages can't use hidden or covered fields to collect your saved details.
- Pages can't open FTP or SFTP addresses without your click.
- An exception for a site's certificate applies only to that site.
- Saker no longer opens saved web pages (web archives), because they could pose as the original site.
- Extensions can't gain access without you seeing it, and need permission to see the tabs you closed.
- When an extension starts another app, such as a password manager, that app doesn't get Saker's camera or folder access.
- The updater checks the new app again after installing it and puts the old one back if something is wrong.

## Known issues

- Some Firefox extensions don't fully work, because WebKit doesn't support everything they use.
- FTP isn't encrypted. Saker marks it Not encrypted; use SFTP or FTPS if the server has it.
- Saker can't tell when a site requires HTTPS (HSTS), so it still offers the certificate warning bypass on those
  sites.

Report problems with Help › Send Feedback or on [GitHub](https://github.com/Nebyular/saker-browser/issues).
