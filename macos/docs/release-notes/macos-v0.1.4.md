# Saker for macOS 0.1.4

If you're on the Development channel, Saker will offer this update on its own. To install it fresh, download
`Saker-macos-arm64.dmg` and drag Saker to Applications. It needs macOS 27 on an Apple silicon Mac.

## New

- The address bar fills in sites as you type. Type `exa` and it suggests `example.com`: press Return to go there, keep typing to
  ignore it, or press Delete to remove it. It only uses your own history and favourites, and nothing you type leaves your
  Mac until you press Return.
- One click selects the whole address. Click again to place the cursor.
- The first row under the address bar shows where Return will take you. If you've chosen a search engine, you can search for
  what you typed instead.
- When you open a link in a new tab, Back closes that tab and returns you to the page you came from. Forward brings it
  back if you haven't done anything else in between. Swiping with two fingers works too.
- You can remove profiles you don't need in Saker › Profiles…. One profile is the default and can't be removed, but you can
  make any profile the default.
- A button in the address bar pops a playing video out into a small player. You can also press ⌥⌘P.
- All your extensions are behind one Extensions button. Pin the ones you want to keep in the toolbar.

## Changed

- When a download starts, the file flies to the Downloads button. The button shows a progress ring, and a light in your Mac's
  accent colour runs down the arrow until it's done.
- When you have more tabs than fit, arrows at the ends of the tab bar scroll to the rest.
- Dragging a tab shows a line where it will land.

## Fixed

- Sending a video back from the small player opens its tab again.

## Before you remove a profile

Removing a profile deletes its history, favourites, saved addresses, settings, extensions and website sign-ins from this Mac,
and you can't undo it. Files you downloaded stay. If it used Saker Sync, your server and other devices keep what was synced.

If you remove the first profile Saker made and later go back to 0.1.3 or earlier, that version won't list your other profiles.
Their data stays on your Mac.

## Known issues

- On macOS 27.3, a website that builds a very large file in the browser (over about 100 MB), such as a game patcher, can
  fail. The fault is in macOS.
- Some Firefox extensions don't fully work, because WebKit doesn't support everything they use.
- FTP isn't encrypted. Saker marks it Not encrypted; use SFTP or FTPS if the server has it.
- Saker can't tell when a site requires HTTPS (HSTS), so it still offers the certificate warning bypass on those
  sites.

Report problems with Help › Send Feedback or on [GitHub](https://github.com/Nebyular/saker-browser/issues).
