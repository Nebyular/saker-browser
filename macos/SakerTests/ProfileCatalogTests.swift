import Foundation
import Testing
@testable import Saker

struct ProfileCatalogTests {
    private func temporaryDirectory() throws -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    @Test func startsWithThePersonalProfileInSakersFolder() throws {
        let catalog = ProfileCatalog()
        #expect(catalog.entries.map(\.name) == ["Personal"])
        #expect(catalog.current == ProfileCatalog.defaultID && catalog.isValid)
        let root = URL(fileURLWithPath: "/tmp/Saker")
        #expect(ProfileCatalog.directory(for: ProfileCatalog.defaultID, in: root) == root)
        #expect(ProfileCatalog.storageIdentifier(for: ProfileCatalog.defaultID) == nil)
    }

    @Test func createRenameAndSelectFollowWindowsRules() throws {
        var catalog = ProfileCatalog()
        let work = try catalog.create(named: "  Work ")
        #expect(work.name == "Work" && UUID(uuidString: work.id) != nil)
        #expect(ProfileCatalog.directory(for: work.id, in: URL(fileURLWithPath: "/tmp/Saker")).path == "/tmp/Saker/Profiles/\(work.id)")
        #expect(ProfileCatalog.storageIdentifier(for: work.id) == UUID(uuidString: work.id))
        #expect(throws: ProfileCatalog.CatalogError.duplicateName) { try catalog.create(named: "work") }
        #expect(throws: ProfileCatalog.CatalogError.invalidName) { try catalog.create(named: "   ") }
        #expect(throws: ProfileCatalog.CatalogError.invalidName) { try catalog.create(named: String(repeating: "x", count: 81)) }
        #expect(throws: ProfileCatalog.CatalogError.invalidName) { try catalog.create(named: "Tab\there") }
        #expect(throws: ProfileCatalog.CatalogError.duplicateName) { try catalog.rename(work.id, to: "PERSONAL") }
        try catalog.rename(work.id, to: "Office")
        try catalog.select(work.id)
        #expect(catalog.currentEntry.name == "Office")
        #expect(throws: ProfileCatalog.CatalogError.unknownProfile) { try catalog.select("nope") }
        for number in 3...ProfileCatalog.limit { _ = try catalog.create(named: "Profile \(number)") }
        #expect(throws: ProfileCatalog.CatalogError.full) { try catalog.create(named: "One too many") }
    }

    @Test func savesLoadsAndSetsDamagedCatalogAside() throws {
        let root = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: root) }
        #expect(ProfileCatalog.load(from: root) == ProfileCatalog())
        var catalog = ProfileCatalog()
        let work = try catalog.create(named: "Work")
        try catalog.select(work.id)
        try catalog.save(to: root)
        #expect(ProfileCatalog.load(from: root) == catalog)

        // A catalog without the first profile, or pointing at an unknown one, is not trusted.
        let broken = #"{"version":1,"current":"default","entries":[{"id":"\#(UUID().uuidString)","name":"Only"}]}"#
        try Data(broken.utf8).write(to: root.appendingPathComponent(ProfileCatalog.fileName))
        #expect(ProfileCatalog.load(from: root) == ProfileCatalog())
        let names = try FileManager.default.contentsOfDirectory(atPath: root.path)
        #expect(names.contains { $0.hasPrefix("profiles.damaged-") })
        #expect(!names.contains(ProfileCatalog.fileName))
    }
}

struct ProfileColourTests {
    @Test func profilesGetDistinctColoursAndKeepTheirChoice() throws {
        var catalog = ProfileCatalog()
        #expect(catalog.colour(of: ProfileCatalog.defaultID) == .blue)
        let work = try catalog.create(named: "Work")
        #expect(catalog.colour(of: work.id) == .purple)
        try catalog.setColour(work.id, to: .green)
        #expect(catalog.colour(of: work.id) == .green)
        let next = try catalog.create(named: "Play")
        #expect(catalog.colour(of: next.id) == .purple)
    }

    @Test func anUnknownColourNeverBreaksTheCatalog() throws {
        let json = #"{"version":1,"current":"default","entries":[{"id":"default","name":"Personal","color":"teal"}]}"#
        let catalog = try JSONDecoder().decode(ProfileCatalog.self, from: Data(json.utf8))
        #expect(catalog.isValid)
        #expect(catalog.colour(of: ProfileCatalog.defaultID) == .blue)
        // Catalogs from before colours still read.
        let old = #"{"version":1,"current":"default","entries":[{"id":"default","name":"Personal"}]}"#
        #expect(try JSONDecoder().decode(ProfileCatalog.self, from: Data(old.utf8)).isValid)
    }

    @Test func encryptionNamesArePlain() {
        #expect(EncryptionSummary.name(of: .TLSv13) == "TLS 1.3")
        #expect(EncryptionSummary.name(of: .TLSv10).contains("outdated"))
        #expect(EncryptionSummary.name(of: .AES_256_GCM_SHA384) == "TLS_AES_256_GCM_SHA384")
    }
}
