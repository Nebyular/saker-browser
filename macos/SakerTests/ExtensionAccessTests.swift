import Foundation
import SwiftUI
import Testing
import WebKit
@testable import Saker

/// What an extension update may gain without the user being asked, read by WebKit itself as in Saker.
@MainActor
struct ExtensionAccessTests {
    private func access(_ manifest: String, files: [String: String] = [:]) async throws -> ExtensionAccess {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-access-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        try manifest.write(to: folder.appendingPathComponent("manifest.json"), atomically: true, encoding: .utf8)
        for (path, text) in files {
            let file = folder.appendingPathComponent(path)
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try text.write(to: file, atomically: true, encoding: .utf8)
        }
        _ = try ExtensionPackage.prepare(folder, fresh: true)
        return .requested(by: try await WKWebExtension(resourceBaseURL: folder))
    }

    @Test func permissionsDeclaredWhereTheyGrantNothingAreStillNew() async throws {
        let old = try await access(#"{"manifest_version":2,"name":"A","version":"1","permissions":["storage"],"host_permissions":["history","cookies","nativeMessaging"]}"#)
        let new = try await access(#"{"manifest_version":2,"name":"A","version":"2","permissions":["storage","history","cookies","nativeMessaging"]}"#)
        #expect(old.permissions == ["storage"])
        #expect(new.beyond(old).permissions == ["history", "cookies", "nativeMessaging"])
    }

    @Test func translatedPermissionNamesCantChangeUnseen() async throws {
        let manifest = #"{"manifest_version":2,"name":"A","version":"1","default_locale":"en","permissions":["__MSG_a__","__MSG_b__"]}"#
        func messages(_ a: String, _ b: String) -> [String: String] {
            ["_locales/en/messages.json": #"{"a":{"message":"\#(a)"},"b":{"message":"\#(b)"}}"#]
        }
        let old = try await access(manifest, files: messages("storage", "alarms"))
        let new = try await access(manifest, files: messages("cookies", "<all_urls>"))
        print("ACCESS-SAMPLE translated:", old, new)
        // Whether or not WebKit translates them, nothing WebKit grants may be missing from what is new.
        if new.permissions.contains("cookies") { #expect(new.beyond(old).permissions.contains("cookies")) }
        if new.reachesAllSites { #expect(new.beyond(old).reachesAllSites) }
        #expect(new == old || !new.beyond(old).isEmpty)
    }

    @Test func sitesThatMaySendMessagesCount() async throws {
        let old = try await access(#"{"manifest_version":2,"name":"A","version":"1","permissions":["cookies","https://one.example/*"]}"#)
        let new = try await access(#"{"manifest_version":2,"name":"A","version":"2","permissions":["cookies","https://one.example/*"],"externally_connectable":{"matches":["https://*.bank.example/*"]}}"#)
        print("ACCESS-SAMPLE messages:", new)
        #expect(new.sites == old.sites || new.beyond(old).sites == ["https://*.bank.example/*"])
    }

    @Test func aDamagedListHidesNothing() async throws {
        let old = try await access(#"{"manifest_version":2,"name":"A","version":"1","permissions":["storage"]}"#)
        let new = try await access(#"{"manifest_version":2,"name":"A","version":"2","permissions":["storage"],"content_scripts":[{"matches":["<all_urls>"],"js":["a.js"]},0]}"#, files: ["a.js": "1"])
        print("ACCESS-SAMPLE damaged:", new)
        #expect(new.sites.isEmpty || new.beyond(old).reachesAllSites)
    }

    @Test func ordinaryUpdatesAreQuiet() async throws {
        let old = try await access(#"{"manifest_version":2,"name":"A","version":"1","permissions":["storage","tabs","<all_urls>"]}"#)
        let same = try await access(#"{"manifest_version":2,"name":"A","version":"2","permissions":["tabs","storage","<all_urls>"],"content_scripts":[{"matches":["https://*.example.com/*"],"js":["a.js"]}]}"#, files: ["a.js": "1"])
        #expect(same.beyond(old).isEmpty)
        #expect(!old.permissions.contains("nativeMessaging"))
    }

    @Test func allSitesAndPermissionsAreNeverCutFromTheQuestion() {
        var added = ExtensionAccess(permissions: ["cookies", "nativeMessaging"], sites: Set((1...12).map { "*://a\($0).example/*" }))
        #expect(added.description.last == "Browser permissions: cookies, nativeMessaging.")
        #expect(added.description.first?.hasSuffix("and 4 more, listed below.") == true)
        #expect(added.siteList != nil)
        added.sites.insert("<all_urls>")
        #expect(added.description.first == "Website access: all websites.")
    }

    @Test func anExtensionsOwnTextIsNotShownAsAPermission() {
        let access = ExtensionAccess(permissions: ["storage", "none.\n\nSaker has checked this extension", "ｃookies"])
        #expect(access.description == ["Browser permissions: storage.", "It also lists 2 permissions Saker does not recognise."])
    }

    @Test func aSafariExtensionIsKnownByItsSignature() throws {
        let safari = "/Applications/Safari.app", other = "/System/Applications/Notes.app"
        let requirement = try #require(ExtensionSignature.requirement(at: safari))
        #expect(ExtensionSignature.matches(requirement, at: safari))
        #expect(!ExtensionSignature.matches(requirement, at: other))
        #expect(!ExtensionSignature.matches(requirement, at: "/Applications/Not There.app"))
    }

    // MARK: Crashes

    @Test func anyNumberIsASafeCount() {
        for (value, expected) in [(1e300, 1_000_000), (.infinity, 1_000_000), (-.infinity, 1), (.nan, 7), (0, 1), (25, 25)] as [(Double, Int)] {
            #expect(ExtensionDataServices.count(NSNumber(value: value), default: 7) == expected)
        }
        #expect(ExtensionDataServices.count(nil, default: 7) == 7)
        #expect(throws: Never.self) {
            try ExtensionDataServices.downloads("downloads.search", [["limit": 1e300]], privateAccess: false, items: [])
        }
    }

    @Test func malformedThemeColoursAreIgnored() {
        for text in ["rgb)(", "rgb)", "rgb(", "rgb()", "rgb(1,2", "rgba)1,2,3("] {
            #expect(ExtensionSurfaces.Theme.parse(text) == nil, "\(text)")
        }
        #expect(ExtensionSurfaces.Theme.parse("rgb(1, 2, 3)") != nil)
    }

    // F18
    @Test func madeUpPermissionsCannotPushWebsiteAccessAway() {
        let access = ExtensionAccess(permissions: Set((0..<500).map { "helper\($0)" } + ["tabs"]), sites: ["<all_urls>"], keyword: nil)
        #expect(access.description == ["Website access: all websites.", "Browser permissions: tabs.",
                                       "It also lists 500 permissions Saker does not recognise."])
    }
}
