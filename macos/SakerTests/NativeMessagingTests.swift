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
        ]), into: parent)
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
            try ExtensionPackage.install(zip([("readme.txt", "hi")]), into: parent)
        }
        #expect(throws: ExtensionPackage.PackageError.unsafePath("a//b.js")) {
            try ExtensionPackage.install(zip([("manifest.json", #"{"manifest_version":2}"#), ("a//b.js", "")]), into: parent)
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
        let installed = try ExtensionPackage.install(zip([("manifest.json", manifest), ("bg.html", "<html><head></head></html>")]), into: parent)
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
