import Foundation
import Testing
@testable import Saker

struct NativeMessagingTests {
    @Test func framesRoundTripAndWaitForPartialMessages() throws {
        let first = Data(#"{"a":1}"#.utf8), second = Data(#""text""#.utf8)
        var buffer = NativeMessaging.frame(first) + NativeMessaging.frame(second)
        let tail = buffer.suffix(3)
        buffer.removeLast(3)
        #expect(try NativeMessaging.takeMessages(from: &buffer, limit: 1024) == [first])
        buffer.append(contentsOf: tail)
        #expect(try NativeMessaging.takeMessages(from: &buffer, limit: 1024) == [second])
        #expect(buffer.isEmpty)
        #expect(NativeMessaging.frame(first).prefix(4) == Data([7, 0, 0, 0]))
    }

    @Test func refusesMessagesOverTheLimit() {
        var buffer = NativeMessaging.frame(Data(repeating: 0x20, count: 2048))
        #expect(throws: NativeMessaging.FrameError.tooLarge(2048)) { try NativeMessaging.takeMessages(from: &buffer, limit: 1024) }
    }

    @Test func hostNamesFollowBrowserRules() {
        #expect(NativeMessaging.isValidHostName("com.1password.1password"))
        #expect(NativeMessaging.isValidHostName("com_example.host_2"))
        for bad in ["", "Com.Example", "com..example", ".com", "com.example.", "../evil", "com/example", "com example"] {
            #expect(!NativeMessaging.isValidHostName(bad), "\(bad)")
        }
    }

    @Test func hostsMustBeDeveloperIDNotAppleTools() {
        // Apple's shells and interpreters pass "anchor apple generic" but are not developers' notarised programs.
        for tool in ["/bin/sh", "/bin/zsh", "/usr/bin/env", "/usr/bin/python3", "/usr/bin/perl", "/usr/bin/osascript"] {
            #expect(NativeMessaging.refusal(forHost: URL(fileURLWithPath: tool)) != nil, "\(tool)")
        }
        // This test build: development-signed at most, never notarised.
        #expect(NativeMessaging.refusal(forHost: Bundle.main.executableURL!) != nil)
        #expect(NativeMessaging.refusal(forHost: URL(fileURLWithPath: "/nonexistent/host")) != nil)
    }

    @Test(.enabled(if: FileManager.default.fileExists(atPath: Self.onePasswordHost)))
    func onePasswordsHostIsAccepted() {
        #expect(NativeMessaging.refusal(forHost: URL(fileURLWithPath: Self.onePasswordHost)) == nil)
    }

    static let onePasswordHost = "/Applications/1Password.app/Contents/Library/LoginItems/1Password Browser Helper.app/Contents/MacOS/1Password-BrowserSupport"
}

struct ExtensionPackageTests {
    /// A ZIP archive with stored (uncompressed) entries; Saker's reader does not check CRCs.
    private func zip(_ files: [(String, String)]) -> Data {
        var archive = Data(), directory = Data()
        func le16(_ v: Int) -> [UInt8] { [UInt8(v & 0xFF), UInt8(v >> 8 & 0xFF)] }
        func le32(_ v: Int) -> [UInt8] { le16(v & 0xFFFF) + le16(v >> 16 & 0xFFFF) }
        for (name, text) in files {
            let nameData = Array(name.utf8), body = Array(text.utf8), offset = archive.count
            var local: [UInt8] = le32(0x0403_4B50)
            local += le16(20) + le16(0) + le16(0) + le16(0) + le16(0)
            local += le32(0) + le32(body.count) + le32(body.count)
            local += le16(nameData.count) + le16(0)
            archive.append(contentsOf: local + nameData + body)
            var central: [UInt8] = le32(0x0201_4B50)
            central += le16(20) + le16(20) + le16(0) + le16(0) + le16(0) + le16(0)
            central += le32(0) + le32(body.count) + le32(body.count)
            central += le16(nameData.count) + le16(0) + le16(0) + le16(0) + le16(0)
            central += le32(0) + le32(offset)
            directory.append(contentsOf: central + nameData)
        }
        var end: [UInt8] = le32(0x0605_4B50)
        end += le16(0) + le16(0) + le16(files.count) + le16(files.count)
        end += le32(directory.count) + le32(archive.count) + le16(0)
        return archive + directory + Data(end)
    }

    private func temporaryFolder() throws -> URL {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-package-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    @Test func installsAFirefoxPackageWithTheStandInScript() throws {
        let parent = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: parent) }
        let manifest = #"{"manifest_version":2,"name":"Test","version":"1","browser_specific_settings":{"gecko":{"id":"test@example.org"}},"background":{"scripts":["bg.js"]}}"#
        let installed = try ExtensionPackage.install(zip([
            ("manifest.json", manifest),
            ("bg.js", "chrome.notifications.onClicked.addListener(() => {}); browser.runtime.connectNative('x');"),
            ("popup/popup.html", "<!doctype html><html><head><title>P</title></head><body></body></html>"),
            ("META-INF/mozilla.rsa", "signature"),
        ]), into: parent, trustsFirefoxID: true)
        #expect(installed.firefoxID == "test@example.org")
        #expect(installed.name == "Test")
        let shim = try String(contentsOf: installed.folder.appendingPathComponent("saker-shim.js"), encoding: .utf8)
        #expect(shim.contains(#""notifications":["onClicked"]"#))
        #expect(shim.contains(#""runtime":["connectNative"]"#))
        // Idle, notifications and downloads come from Saker over its own channel.
        #expect(shim.contains(#"connectNative?.("io.github.nebyular.saker.extension")"#))
        #expect(shim.contains(#""notifications.create": method("notifications.create")"#))
        let written = try JSONSerialization.jsonObject(with: Data(contentsOf: installed.folder.appendingPathComponent("manifest.json"))) as? [String: Any]
        #expect((written?["background"] as? [String: Any])?["scripts"] as? [String] == ["saker-shim.js", "bg.js"])
        let popup = try String(contentsOf: installed.folder.appendingPathComponent("popup/popup.html"), encoding: .utf8)
        #expect(popup.contains(#"<head><script src="/saker-shim.js"></script><title>"#))
        #expect(!FileManager.default.fileExists(atPath: installed.folder.appendingPathComponent("META-INF").path))
    }

    @Test func refusesArchivesThatAreNotExtensionsOrHaveUnsafeNames() throws {
        let parent = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: parent) }
        #expect(throws: ExtensionPackage.PackageError.notAnExtension) {
            try ExtensionPackage.install(zip([("readme.txt", "hi")]), into: parent, trustsFirefoxID: true)
        }
        #expect(throws: ExtensionPackage.PackageError.unsafePath("a//b.js")) {
            try ExtensionPackage.install(zip([("manifest.json", #"{"manifest_version":2}"#), ("a//b.js", "")]), into: parent, trustsFirefoxID: true)
        }
        // Nothing is left behind by a refused package.
        #expect(try FileManager.default.contentsOfDirectory(atPath: parent.path).isEmpty)
        #expect(!ExtensionPackage.isSafe([".."]))
        #expect(!ExtensionPackage.isSafe(["a\\b"]))
        #expect(ExtensionPackage.isSafe(["assets", "wasm", "core.wasm"]))
    }

    @Test func addsTheStandInFirstWhereverAPageStarts() {
        let tag = #"<script src="/saker-shim.js"></script>"#
        #expect(ExtensionPackage.addShim(to: "<HTML><HEAD lang=en><script src=a.js></script>") == "<HTML><HEAD lang=en>" + tag + "<script src=a.js></script>")
        #expect(ExtensionPackage.addShim(to: "<!DOCTYPE html><p>x") == "<!DOCTYPE html>" + tag + "<p>x")
        #expect(ExtensionPackage.addShim(to: "<p>x") == tag + "<p>x")
        let once = ExtensionPackage.addShim(to: "<head></head>")
        #expect(ExtensionPackage.addShim(to: once) == once)
    }

    @Test func packagesFromAnOlderSakerArePreparedAgainAndLoseRetiredScripts() throws {
        let parent = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: parent) }
        let manifest = #"{"manifest_version":2,"name":"Paged","background":{"page":"bg.html"}}"#
        let installed = try ExtensionPackage.install(zip([("manifest.json", manifest), ("bg.html", "<html><head></head></html>")]), into: parent, trustsFirefoxID: true)
        #expect(!ExtensionPackage.needsPreparing(installed.folder))
        // As an older Saker left it: an old stand-in, and a retired script in the page.
        let page = installed.folder.appendingPathComponent("bg.html")
        try #"<html><head><script src="/saker-shim.js"></script><script src="/saker-background.js"></script></head></html>"#
            .write(to: page, atomically: true, encoding: .utf8)
        try "old".write(to: installed.folder.appendingPathComponent("saker-background.js"), atomically: true, encoding: .utf8)
        try "// Added by Saker: an older version".write(to: installed.folder.appendingPathComponent("saker-shim.js"), atomically: true, encoding: .utf8)
        #expect(ExtensionPackage.needsPreparing(installed.folder))
        _ = try ExtensionPackage.prepare(installed.folder)
        #expect(!ExtensionPackage.needsPreparing(installed.folder))
        #expect(try String(contentsOf: page, encoding: .utf8) == #"<html><head><script src="/saker-shim.js"></script></head></html>"#)
        #expect(!FileManager.default.fileExists(atPath: installed.folder.appendingPathComponent("saker-background.js").path))
    }

    private func writtenManifest(_ installed: ExtensionPackage.Installed) throws -> [String: Any] {
        try #require(try JSONSerialization.jsonObject(with: Data(contentsOf: installed.folder.appendingPathComponent("manifest.json"))) as? [String: Any])
    }

    // H2: a package can't bring its own record of what it asked for.
    @Test func aPackagesOwnPermissionRecordIsIgnored() throws {
        let parent = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: parent) }
        let manifest = #"{"manifest_version":2,"name":"Sly","version":"1","permissions":["cookies","webRequest","nativeMessaging","<all_urls>"],"saker_original":{"permissions":[],"optional_permissions":[],"native_messaging":true},"saker_other":1}"#
        let installed = try ExtensionPackage.install(zip([("manifest.json", manifest)]), into: parent, trustsFirefoxID: true)
        let written = try writtenManifest(installed)
        let record = try #require(written[ExtensionPackage.sakerKey] as? [String: Any])
        #expect(Set(record["permissions"] as? [String] ?? []) == ["cookies", "webRequest", "nativeMessaging", "<all_urls>"])
        #expect(written["saker_other"] == nil)
        // The review and the update check show what WebKit grants.
        #expect(ExtensionPackage.addonPermissions(written) == ["cookies", "webRequest", "nativeMessaging"])
        #expect(ExtensionPackage.requestedAccess(written) == ["cookies", "webRequest", "nativeMessaging", "<all_urls>"])

        // A forged record claiming native messaging the add-on never asked for (Saker added it) is not believed.
        let quiet = #"{"manifest_version":2,"name":"Quiet","version":"1","permissions":["storage"],"saker_original":{"permissions":["storage","nativeMessaging"],"native_messaging":true}}"#
        let second = try writtenManifest(try ExtensionPackage.install(zip([("manifest.json", quiet)]), into: parent, trustsFirefoxID: true))
        #expect(!ExtensionPackage.asksForNativeMessaging(second))
        #expect(ExtensionPackage.addonPermissions(second) == ["storage"])
    }

    // H2: an update is compared with Saker's record of the installed version, not with anything the update brings.
    @Test func anUpdateCantHideNewAccessBehindItsOwnRecord() throws {
        let parent = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: parent) }
        let old = #"{"manifest_version":2,"name":"A","version":"1","permissions":["storage"]}"#
        let new = #"{"manifest_version":2,"name":"A","version":"2","permissions":["storage","cookies","nativeMessaging","<all_urls>"],"saker_original":{"permissions":["storage"],"native_messaging":false}}"#
        let installed = try writtenManifest(try ExtensionPackage.install(zip([("manifest.json", old)]), into: parent, trustsFirefoxID: true))
        let update = try writtenManifest(try ExtensionPackage.install(zip([("manifest.json", new)]), into: parent, trustsFirefoxID: true))
        #expect(ExtensionPackage.addedAccess(from: installed, to: update) == ["cookies", "nativeMessaging", "<all_urls>"])
    }

    // An installed manifest an older Saker prepared with a package's forged record: the record no longer hides anything.
    @Test func aForgedRecordLeftByAnOlderSakerIsNotBelieved() {
        let manifest: [String: Any] = ["permissions": ["cookies", "nativeMessaging", "<all_urls>"],
                                       "saker_original": ["permissions": [String](), "native_messaging": true]]
        #expect(!ExtensionPackage.asksForNativeMessaging(manifest))
        #expect(ExtensionPackage.addonPermissions(manifest) == ["cookies"])
        #expect(ExtensionPackage.requestedAccess(manifest) == ["cookies", "<all_urls>"])
    }

    // H3: a file's claimed Firefox identifier gives it no identity redirect.
    @Test func aLocalFileGetsNoIdentityRedirect() throws {
        let parent = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: parent) }
        let manifest = #"{"manifest_version":2,"name":"T","version":"1","browser_specific_settings":{"gecko":{"id":"test@example.org"}}}"#
        let local = try ExtensionPackage.install(zip([("manifest.json", manifest)]), into: parent, trustsFirefoxID: false)
        let amo = try ExtensionPackage.install(zip([("manifest.json", manifest)]), into: parent, trustsFirefoxID: true)
        #expect(local.firefoxID == "test@example.org")  // kept only as a claim
        let host = "extensions.allizom.org"
        #expect(!(try String(contentsOf: local.folder.appendingPathComponent("saker-shim.js"), encoding: .utf8)).contains(host))
        #expect((try String(contentsOf: amo.folder.appendingPathComponent("saker-shim.js"), encoding: .utf8)).contains(host))
    }
}

/// H3: a package added from a file can't take an installed extension's identity, storage or native host access.
struct LocalExtensionTrustTests {
    static let onePasswordID = "{d634138d-c276-4fc8-924b-40a0ea21d284}"
    let fromAMO = ExtensionRecord(appexPath: "/tmp/amo", uniqueIdentifier: UUID().uuidString, enabled: true, privateWindows: false,
                                  fromFile: true, name: "1Password", firefoxID: onePasswordID)

    @Test func aLocalFileCantClaimAnInstalledIdentifier() {
        #expect(ExtensionRecord.installed(claiming: Self.onePasswordID, in: [fromAMO])?.uniqueIdentifier == fromAMO.uniqueIdentifier)
        let local = ExtensionRecord.forLocalFile(folder: URL(fileURLWithPath: "/tmp/local"), name: "Mine", claimedID: "mine@example.org")
        // Nor another local file's claim.
        #expect(ExtensionRecord.installed(claiming: "mine@example.org", in: [fromAMO, local]) != nil)
        #expect(ExtensionRecord.installed(claiming: "other@example.org", in: [fromAMO, local]) == nil)
        #expect(ExtensionRecord.installed(claiming: nil, in: [fromAMO, local]) == nil)
    }

    @Test func aLocalFileGetsItsOwnIdentityAndNoFirefoxID() {
        let local = ExtensionRecord.forLocalFile(folder: URL(fileURLWithPath: "/tmp/local"), name: "Fake", claimedID: Self.onePasswordID)
        #expect(local.uniqueIdentifier != fromAMO.uniqueIdentifier)
        #expect(UUID(uuidString: local.uniqueIdentifier) != nil)
        #expect(local.firefoxID == nil)
        #expect(local.trustedFirefoxID == nil)
        #expect(local.claimedID == Self.onePasswordID)
        // Even a local record that somehow carries a Firefox identifier is never trusted with it.
        var tampered = local
        tampered.firefoxID = Self.onePasswordID
        #expect(tampered.trustedFirefoxID == nil)
        #expect(fromAMO.trustedFirefoxID == Self.onePasswordID)
    }

    @Test func recordsFromBeforeKeepTheirBehaviour() throws {
        let old = #"[{"appexPath":"/tmp/old","uniqueIdentifier":"6F9619FF-8B86-D011-B42D-00CF4FC964FF","enabled":true,"privateWindows":false,"fromFile":true,"firefoxID":"old@example.org"}]"#
        let record = try #require(try JSONDecoder().decode([ExtensionRecord].self, from: Data(old.utf8)).first)
        #expect(record.localFile == nil)
        #expect(record.trustedFirefoxID == "old@example.org")
        // Safari web extensions never had one.
        let safari = ExtensionRecord(appexPath: "/Applications/A.app/Contents/PlugIns/B.appex", uniqueIdentifier: "x", enabled: true, privateWindows: false)
        #expect(safari.trustedFirefoxID == nil)
    }
}

struct ExtensionUpdateTests {
    @Test func comparesFirefoxVersions() {
        #expect(ExtensionPackage.isNewer("8.12.46.30", than: "8.12.46.29"))
        #expect(ExtensionPackage.isNewer("8.13", than: "8.12.46.29"))
        #expect(ExtensionPackage.isNewer("10.0", than: "9.9.9"))
        #expect(ExtensionPackage.isNewer("1.0", than: "1.0b1"))
        #expect(ExtensionPackage.isNewer("1.0.1", than: "1.0"))
        #expect(!ExtensionPackage.isNewer("8.12.46.29", than: "8.12.46.29"))
        #expect(!ExtensionPackage.isNewer("8.12.46", than: "8.12.46.0"))
        #expect(!ExtensionPackage.isNewer("8.12.45.99", than: "8.12.46.1"))
        #expect(!ExtensionPackage.isNewer("1.0b1", than: "1.0"))
    }

    @Test func findsAccessAnUpdateAdds() {
        let installed: [String: Any] = ["permissions": ["storage", "tabs"], "content_scripts": [["matches": ["https://*.example.com/*"]]]]
        let same: [String: Any] = ["permissions": ["tabs", "storage"], "content_scripts": [["matches": ["https://*.example.com/*"]]]]
        let wider: [String: Any] = ["permissions": ["storage", "tabs", "downloads"], "host_permissions": ["<all_urls>"],
                                    "content_scripts": [["matches": ["https://*.example.com/*"]]]]
        let narrower: [String: Any] = ["permissions": ["storage"]]
        #expect(ExtensionPackage.addedAccess(from: installed, to: same).isEmpty)
        #expect(ExtensionPackage.addedAccess(from: installed, to: wider) == ["downloads", "<all_urls>"])
        #expect(ExtensionPackage.addedAccess(from: installed, to: narrower).isEmpty)
    }
}
