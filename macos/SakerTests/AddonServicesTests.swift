import AppKit
import Foundation
import Testing
@testable import Saker

struct AddonServicesTests {
    func prepared(_ manifest: [String: Any]) throws -> [String: Any] {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-addon-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        try JSONSerialization.data(withJSONObject: manifest).write(to: folder.appendingPathComponent("manifest.json"))
        try "browser.bookmarks.getTree();".write(to: folder.appendingPathComponent("background.js"), atomically: true, encoding: .utf8)
        _ = try ExtensionPackage.prepare(folder)
        // Prepared twice (as after a Saker update): the first record of what the add-on asked for is kept.
        _ = try ExtensionPackage.prepare(folder)
        return try #require(try JSONSerialization.jsonObject(with: Data(contentsOf: folder.appendingPathComponent("manifest.json"))) as? [String: Any])
    }

    @Test func savesWhatTheAddonAskedForAndAddsSakersChannel() throws {
        let manifest = try prepared(["manifest_version": 2, "name": "A", "version": "1",
                                     "permissions": ["bookmarks", "history", "<all_urls>", "https://example.com/*"],
                                     "background": ["scripts": ["background.js"]]])
        #expect((manifest["permissions"] as? [String])?.contains("nativeMessaging") == true)
        #expect(ExtensionPackage.addonPermissions(manifest) == ["bookmarks", "history"])
        #expect(!ExtensionPackage.asksForNativeMessaging(manifest))
        // Updates are compared with what the add-on asked for, not the added permission.
        #expect(!ExtensionPackage.requestedAccess(manifest).contains("nativeMessaging"))
        #expect(ExtensionPackage.addedAccess(from: manifest, to: ["permissions": ["bookmarks", "history", "nativeMessaging", "<all_urls>",
                                                                                "https://example.com/*"]]) == ["nativeMessaging"])
    }

    @Test func anAddonThatAskedForNativeMessagingKeepsIt() throws {
        let manifest = try prepared(["manifest_version": 2, "name": "B", "version": "1", "permissions": ["nativeMessaging", "storage"]])
        #expect(ExtensionPackage.asksForNativeMessaging(manifest))
        #expect(ExtensionPackage.addonPermissions(manifest) == ["nativeMessaging", "storage"])
    }

    @Test @MainActor func shortcutsReadAsFirefoxWritesThem() {
        #expect(ExtensionDataServices.parseShortcut("Ctrl+Shift+Y")! == ("y", [.command, .shift]))
        #expect(ExtensionDataServices.parseShortcut("MacCtrl+Alt+1")! == ("1", [.control, .option]))
        #expect(ExtensionDataServices.parseShortcut("Alt+Comma")! == (",", [.option]))
        #expect(ExtensionDataServices.parseShortcut("Ctrl+Hyper+Y") == nil)
        #expect(ExtensionDataServices.parseShortcut("Ctrl+F13") == nil)
    }

    @Test @MainActor func bookmarkFoldersMapToFirefoxIDs() throws {
        #expect(ExtensionDataServices.folderID("") == ExtensionDataServices.unfiledID)
        #expect(try ExtensionDataServices.folderName(ExtensionDataServices.folderID("Work")) == "Work")
        #expect(throws: (any Error).self) { try ExtensionDataServices.folderName("menu________") }
    }

    @Test @MainActor func themeColoursParseAsFirefoxWritesThem() {
        typealias Theme = ExtensionSurfaces.Theme
        #expect(Theme.parse("#fff") != nil && Theme.parse("#112233") != nil && Theme.parse("#11223380") != nil)
        #expect(Theme.parse("rgb(10, 20, 30)") != nil && Theme.parse("rgba(10 20 30 / 0.5)") != nil)
        #expect(Theme.parse([10, 20, 30]) != nil && Theme.parse("white") != nil)
        #expect(Theme.parse("#12") == nil && Theme.parse("not a colour") == nil && Theme.parse(5) == nil)
        let theme = Theme(["colors": ["frame": "#202020", "tab_selected": "rgb(60, 60, 60)", "tab_text": "#fff", "toolbar": [40, 40, 40]]])
        #expect(theme?.frame != nil && theme?.tabSelected != nil && theme?.tabSelectedText != nil && theme?.toolbar != nil)
        #expect(Theme(["colors": [String: Any]()]) == nil && Theme(["images": ["theme_frame": "a.png"]]) == nil)
    }

    @Test func omniboxDescriptionsLoseTheirMarkup() {
        #expect(ExtensionSurfaces.plainDescription("Search <match>saker</match> in <url>example.com</url> <dim>(3)</dim>")
                == "Search saker in example.com (3)")
        #expect(ExtensionSurfaces.plainDescription("a &lt;b&gt; &amp; c") == "a <b> & c")
    }
}
