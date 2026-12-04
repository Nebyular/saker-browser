# Milestone 2 test record: everyday browsing

- Date: 2026-11-28 to 2026-11-29
- Build: branch `m2-everyday-browsing`, built with `swiftc` from the Command Line Tools (Xcode not installed), ad-hoc
  signed with `Saker/Saker.entitlements` (App Sandbox, Hardened Runtime). macOS 27.2.1, Apple Silicon.
- Method: unit tests, plus driving the running app with real keyboard and mouse input against a local test server
  on 127.0.0.1 (test pages, made-up sign-in credentials, generated files).

## Unit tests

11 tests pass: `AddressResolverTests` (9) and `DownloadNamingTests` (2: unsafe names cleaned, no overwriting).

## Manual checks

| Feature | Check | Result |
| --- | --- | --- |
| Page dialogs | alert, confirm (OK and Cancel) and prompt appear as sheets titled "<host> says"; results reach the page | Pass |
| File uploads | The file picker opens as a sheet; the page receives the chosen file | Pass |
| Sign-in prompts | Basic auth prompt names the server and realm, warns on plain HTTP | Pass |
| | Cancel shows the server's own 401 page | Pass |
| | Wrong password: "The server rejected the previous credentials…", username kept | Pass |
| | Correct test credentials sign in | Pass |
| Reload | ⌘R reloads | Pass |
| Find in page | ⌘F focuses the find field; typing finds and highlights; "Not found" for missing text | Pass (after fix) |
| | Return / ⇧Return step through matches; ⌘G finds next; Escape closes the bar | Pass |
| Zoom | View › Zoom In twice gives 125% and shows the indicator; clicking it resets to 100% | Pass |
| Downloads | A `Content-Disposition: attachment` response downloads; WebKit sanitised `../.report.txt` to `_.report.txt` inside Downloads | Pass |
| | A type WebKit cannot show (`application/octet-stream`) downloads | Pass |
| | Panel shows progress ("1.2 MB of 5.2 MB"), Cancel, Retry, Copy Link, Show in Finder | Pass |
| | Cancel leaves no partial file; Retry restarts under the same name and completes | Pass (after fix) |
| | Existing file names are not overwritten (`blob (1).dat`) | Pass |
| | Copy Link puts the source address on the clipboard; Show in Finder brings Finder forward | Pass |
| | Downloaded files carry `com.apple.quarantine` (agent "Saker") | Pass |
| Context menus | Link menu shows Open Link, Open Link in New Tab, Copy Link, Share, Services; "Open Link in New Tab" opens a tab | Pass |
| Form controls | Text, select, checkbox, radio, range, button, date, colour and progress draw as native macOS controls; the select menu opens | Pass |
| Window tabs | View menu no longer shows the system's Show Tab Bar / Show All Tabs | Pass |

## Fixed during testing

- The find field did not take focus when the bar first appeared.
- Starting a download showed "Couldn't open the page: Frame load interrupted" (WebKitErrorDomain 102 is now ignored).
- A cancelled or failed download that cannot be resumed left its partial file in Downloads.
- Download rows in the panel were not left-aligned.
- "Download Linked File" / "Download Image" did nothing (WebKit gives context-menu downloads only to a private
  delegate); the items are removed.
- macOS window tabbing (a second tab system) is turned off.

## Not tested or not possible

- Leaving a page with unsaved changes (beforeunload): the system WebKit has no public API for it on macOS.
- Saving a linked file or image from the context menu (see above).
- Zoom and Stop keyboard shortcuts (⌘+, ⌘-, ⌘0, ⌘.) were not pressed; zoom was exercised through the View menu.
- The native date and colour pickers were not opened.
- Resuming a download from resume data (the test server does not support ranges); restart from scratch was tested.
- Building, running or testing from Xcode.
- Each ad-hoc rebuild made macOS ask again for Downloads-folder access (TCC); a consistently signed build should not.
