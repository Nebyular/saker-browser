# Saker for macOS 0.1.2

If you're on the Development channel, Saker will offer this update on its own. To install it fresh, download
`Saker-macos-arm64.dmg` and drag Saker to Applications.

## New

- A browser menu at the end of the toolbar. Favourites now has its own star button, which you can turn off in
  Settings › Appearance.
- Site icons on tabs, favourites and history.
- A downloads button and window. Downloads pause and resume, even after you quit Saker, if the server allows it. You
  can delete a finished file or remove it from the list.
- Browse FTP, FTPS and SFTP servers and download from them. You can't upload yet.
- A PDF viewer with page pictures, search, zoom, printing and saving.
- A Sync button that shows whether you're synced, and helps you set it up or fix a problem.
- The list of websites storing data can be searched and filtered.

## Fixed

- A little more space between Search Tabs and New Tab.
- About shows the full licence, GPL-3.0-or-later.

## Known issues

- Some Firefox extensions don't fully work, because WebKit doesn't support everything they use.
- FTP isn't encrypted. Saker marks it Not encrypted; use SFTP or FTPS if the server has it.
- Saker can't tell when a site requires HTTPS (HSTS), so it still offers the certificate warning bypass on those
  sites.

Report problems with Help › Send Feedback or on [GitHub](https://github.com/Nebyular/saker-browser/issues).
