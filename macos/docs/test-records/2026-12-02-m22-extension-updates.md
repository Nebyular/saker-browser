# Milestone 22 test record: automatic extension updates; release script

- Date: 2026-12-02
- Build: branch `m22-extension-updates`, Xcode archive exported for Developer ID, installed in /Applications.

## Unit tests

Xcode: the extension suites pass (9 tests), including new ones: Firefox-style version comparison (numeric parts,
missing parts, pre-release suffixes) and the access an update adds (permissions, host permissions, content-script
sites; reordering or removing access needs no review).

## Checks

| Check | Result |
| --- | --- |
| Settings › Extensions › Update 1Password (m21), latest installed | "1Password is up to date. Version 8.12.46.29 is installed." |
| Automatic check a minute after launch, with a temporary launch argument making Saker treat the installed 1Password as 8.12.46.28 (removed afterwards) | Downloaded 8.12.46.29 from addons.mozilla.org, checked it, installed it in place ("Extension updated: 1Password – Password Manager 8.12.46.29"); the extension reloaded and reconnected to the 1Password app; still signed in and unlocked |
| Test extension and its files from m21 | Removed through Settings › Extensions › Remove…; test files deleted |
| Release script `tools/release/make-dmg.sh`, after the user saved notarytool credentials (`saker-notary`) | Archived, exported for Developer ID, app notarised ("Accepted") and stapled; `Saker-0.1.0.dmg` (5.7 MB, SHA-256 def049bb…801b2) notarised ("Accepted") and stapled |
| The app, from the disk image marked as downloaded (quarantine) | `spctl`: accepted, "Notarized Developer ID"; `syspolicy_check distribution`: "App passed all pre-distribution checks" |
| The disk image, first build | Unsigned: the Developer ID certificate was Xcode's cloud-managed one, which `codesign` cannot use. `syspolicy_check distribution` failed it; `spctl --type open` rejected it ("no usable signature") |
| Local Developer ID certificate (2026-12-03) | Xcode could not create one ("only the Account Holder": Xcode reports the user's role as Admin). Instead a key and signing request were made on this Mac, the user created the certificate on developer.apple.com, and it was imported with its key into the login keychain (key usable by `codesign` only; temporary key files deleted). Valid to 2028-01-01 |
| The disk image, rebuilt (`Saker-0.1.0.dmg`, 5.7 MB, SHA-256 b1a9a7cc…3c3a0a) | Signed "Developer ID Application: Jack Ford (S22LNATS7C)", notarised and stapled; marked as downloaded: `spctl` accepted ("Notarized Developer ID"), `syspolicy_check distribution`: "passed all pre-distribution checks" |

## Not verified

- An update asking for new access (the review), and "Not Now" being remembered.
- Get 1Password on a Mac without it.
- 1Password locking when the Mac locks or after idle.
- Opening the disk image on another Mac.
