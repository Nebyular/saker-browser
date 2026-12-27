# Saker for macOS 0.1.3

The first Release since 0.1.0. It adds Saker Sync, tab groups, downloads that resume, a PDF viewer and FTP, and has many
security and reliability fixes. It needs macOS 27 on an Apple silicon Mac.

**If you're on 0.1.0, install this one by hand.** Automatic updates in 0.1.0 found new versions but never downloaded
them. Open Settings › Advanced and click Download Update, or download `Saker-macos-arm64.dmg` and drag Saker to
Applications. After that, updates install on their own again.

## New

- Tab groups: put tabs in a group, give it a name and any colour, and fold it away when you don't need it. Right-click a tab
  to start one, or drag tabs into it. Pinned tabs can have a colour too.
- Saker Sync keeps a profile the same on your Macs and PCs: favourites, Reading List, history, saved addresses, pinned
  tabs, tab groups, settings and extensions from addons.mozilla.org. You can also see the tabs open on your other devices.
  It goes through a [Saker Sync Server](https://github.com/Nebyular/saker-sync-server) that you run (version 0.1.1 or later).
  Everything is encrypted with your passphrase first, so the server can't read it. If you lose the passphrase, your synced
  data can't be recovered.
- Downloads pause and resume, even after you quit Saker, if the server allows it. There's a downloads button and window.
- A PDF viewer with page pictures, search, zoom, printing and saving.
- Browse FTP, FTPS and SFTP servers and download from them. You can't upload yet.
- A favourites bar, a Favourites menu, site icons, a Home button and a browser menu in the toolbar.
- An Extensions menu, where you can pin extensions to the toolbar.
- Each profile has a colour, and you can switch profiles from the toolbar.
- Error pages say what went wrong. After a warning, you can visit a site with a certificate error until you quit.
- Click the padlock to see the site's certificate and encryption.
- About Saker lists the open-source projects Saker uses, with their licences and links.

## Changed

- Fill Address shows the details it will fill and asks first. Fields you can't see are left empty.
- When an extension update asks for more access, Saker shows all of it before installing.
- Pop-ups, downloads, notifications and links to other apps need a click on the page. A page that wants to save
  several files asks once.
- Messages from a page name the site, and full screen shows the site's name and how to leave.
- In HTTPS-only mode, Saker asks before saving a file that isn't encrypted.
- Clearing history also clears recently closed tabs and saved Back lists.

## Fixed

- Automatic updates download and install.
- A faulty extension could make Saker crash each time it opened.
- Removing an extension also removes the data it stored.
- Damaged bookmark files no longer freeze an import.
- Closing a tab stops its page straight away.

## Security

- A page can't make the address bar show another site's address.
- A sign-in box from one site no longer appears over another site's page.
- Pages can't use hidden or covered fields to collect your saved details.
- Extensions can't gain access without you seeing it, or take over another extension's data.
- Password manager helpers have to be signed by a known developer, and don't get Saker's camera or folder access.
- Saker no longer opens saved web pages (web archives), because they could pose as the original site.
- The updater checks the new app again after installing it and puts the old one back if something is wrong.

## Known issues

- Some Firefox extensions don't fully work, because WebKit doesn't support everything they use.
- FTP isn't encrypted. Saker marks it Not encrypted; use SFTP or FTPS if the server has it.
- Saker can't tell when a site requires HTTPS (HSTS), so it still offers the certificate warning bypass on those
  sites.

Report problems with Help › Send Feedback or on [GitHub](https://github.com/Nebyular/saker-browser/issues).
