#!/bin/zsh
# Builds Saker for distribution: an Xcode archive exported for Developer ID, notarised by Apple and stapled, in a
# .dmg that is notarised and stapled too.
#
# Needs: Xcode, a Developer ID Application certificate with its key in the login keychain, and notarytool credentials saved
# once in the keychain:
#   xcrun notarytool store-credentials saker-notary --apple-id <Apple ID> --team-id S22LNATS7C
# (it asks for an app-specific password made at account.apple.com).
#
# Usage: tools/release/make-dmg.sh <output folder> [keychain profile, default saker-notary]
# Set VERSION=x.y.z to build that version instead of the project's.
# Set CHANNEL=release (default) or development: the channel the build belongs to (its trust file's installedChannel).
# Set COMMIT=<public repository commit> on Development builds; About shows it beside the WebKit version.
set -euo pipefail
OUT=${1:?output folder}
PROFILE=${2:-saker-notary}
CHANNEL=${CHANNEL:-release}
COMMIT=${COMMIT:-}
TEAM=S22LNATS7C
export DEVELOPER_DIR=${DEVELOPER_DIR:-/Applications/Xcode.app/Contents/Developer}
ROOT=${0:A:h:h:h}
[[ $CHANNEL == release || $CHANNEL == development ]] || { echo "CHANNEL must be release or development" >&2; exit 1; }
[[ -z $COMMIT || $COMMIT =~ '^[0-9a-f]{7,40}$' ]] || { echo "COMMIT must be a commit id" >&2; exit 1; }
# Only committed code is released.
if [[ -n $(git -C "$ROOT" status --porcelain) ]]; then echo "The working tree has uncommitted changes." >&2; exit 1; fi
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$OUT"

# Build from the committed files alone (ignored ones stay out), with the channel set in the copy's trust file, so the
# source tree is never changed.
mkdir "$WORK/src"
git -C "$ROOT" archive --format=tar HEAD | tar -x -C "$WORK/src"
TRUST="$WORK/src/Saker/Resources/SakerUpdates.json"
sed -i '' -E "s/\"installedChannel\": \"[a-z]+\"/\"installedChannel\": \"$CHANNEL\"/" "$TRUST"
grep -q "\"installedChannel\": \"$CHANNEL\"" "$TRUST" || { echo "Could not set the channel" >&2; exit 1; }
SRC="$WORK/src"

cat > "$WORK/ExportOptions.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>method</key><string>developer-id</string>
<key>teamID</key><string>$TEAM</string>
<key>signingStyle</key><string>automatic</string>
<key>destination</key><string>export</string>
</dict></plist>
PLIST

echo "Archiving…"
xcodebuild -project "$SRC/Saker.xcodeproj" -scheme Saker -configuration Release -archivePath "$WORK/Saker.xcarchive" \
  -derivedDataPath "$WORK/dd" archive DEVELOPMENT_TEAM=$TEAM CODE_SIGN_STYLE=Automatic -allowProvisioningUpdates -quiet \
  ${VERSION:+MARKETING_VERSION=$VERSION} SAKER_SOURCE_COMMIT=$COMMIT
echo "Exporting for Developer ID…"
xcodebuild -exportArchive -archivePath "$WORK/Saker.xcarchive" -exportPath "$WORK/export" \
  -exportOptionsPlist "$WORK/ExportOptions.plist" -allowProvisioningUpdates -quiet
APP="$WORK/export/Saker.app"
codesign --verify --deep --strict "$APP"
VERSION=$(/usr/libexec/PlistBuddy -c "Print CFBundleShortVersionString" "$APP/Contents/Info.plist")
grep -q "\"installedChannel\": \"$CHANNEL\"" "$APP/Contents/Resources/SakerUpdates.json" || { echo "The built app has the wrong channel" >&2; exit 1; }

echo "Notarising the app…"
ditto -c -k --keepParent "$APP" "$WORK/Saker.zip"
xcrun notarytool submit "$WORK/Saker.zip" --keychain-profile "$PROFILE" --wait
xcrun stapler staple "$APP"

echo "Making the disk image…"
mkdir "$WORK/dmg"
ditto "$APP" "$WORK/dmg/Saker.app"
ln -s /Applications "$WORK/dmg/Applications"
DMG="$OUT/Saker-$VERSION.dmg"
rm -f "$DMG"
hdiutil create -volname "Saker" -srcfolder "$WORK/dmg" -fs HFS+ -format UDZO -quiet "$DMG"
# The disk image is signed with a Developer ID certificate whose key is in the keychain (the Account Holder makes it
# on developer.apple.com; Xcode's cloud-managed certificate cannot sign files outside an export).
codesign --sign "Developer ID Application: Jack Ford ($TEAM)" --timestamp "$DMG"
xcrun notarytool submit "$DMG" --keychain-profile "$PROFILE" --wait
xcrun stapler staple "$DMG"

echo "Checking…"
spctl --assess --type execute -vv "$APP"
spctl --assess --type open --context context:primary-signature -vv "$DMG"
shasum -a 256 "$DMG"
echo "Done: $DMG"
