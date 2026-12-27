import Foundation
import Testing
@testable import Saker

/// Merging (spec 6) between devices through an in-memory stand-in for the server. No network, files or Keychain.
struct SyncMergeTests {
    static let space = "8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b"
    /// A few minutes ahead of the clock, as another device's may be; far ahead is refused (see `SyncStampTests`).
    static let soon = SyncClock.currentMillis() + 600_000
    static func stamp(_ millis: Int64, _ device: String) -> String { SyncClock.Stamp(millis: millis, counter: 0, device: device).text }
    static let keys = SyncSpaceKeys(dataKey: SyncCrypto.random(32), idKey: SyncCrypto.random(32))

    /// Keeps each record's latest envelope, with a cursor, as the server does.
    final class Server {
        var records: [String: SyncAPI.Envelope] = [:]
        var cursor: Int64 = 0

        func post(_ envelopes: [SyncAPI.Envelope]) {
            for var envelope in envelopes {
                cursor += 1
                envelope.cursor = cursor
                records[SyncSpaceState.key(envelope.collection, envelope.id)] = envelope
            }
        }

        func since(_ since: Int64) -> [SyncAPI.Envelope] {
            records.values.filter { ($0.cursor ?? 0) > since }.sorted { ($0.cursor ?? 0) < ($1.cursor ?? 0) }
        }
    }

    struct Device {
        var engine: SyncEngine
        var data: SyncLocalData
        var merged = false

        init(_ name: String, data: SyncLocalData = Device.empty()) {
            engine = SyncEngine(space: SyncMergeTests.space, keys: SyncMergeTests.keys, state: SyncSpaceState(device: name))
            self.data = data
        }

        static func empty() -> SyncLocalData {
            SyncLocalData(favourites: [], readingList: [], settings: BrowserSettings(), profileName: "Personal", profileColour: "blue")
        }

        /// One sync as SyncSession does it: local changes, then the server's, then uploads.
        @discardableResult
        mutating func sync(_ server: Server, now: Int64? = nil) -> SyncEngine.ApplyResult {
            if merged { engine.capture(data, now: now) }
            let result = engine.apply(server.since(engine.state.cursor), to: &data)
            if !merged {
                // First sync: remote first, then what is only here (6.3).
                engine.capture(data, now: now)
                merged = true
            }
            engine.state.cursor = server.cursor
            let uploads = engine.pendingUploads(maxRecordBytes: 262_144)
            server.post(uploads.map(\.envelope))
            engine.markUploaded(uploads)
            engine.state.cursor = server.cursor
            return result
        }

        func titles(in folder: String = "") -> [String] { data.favourites.filter { $0.folder == folder }.map(\.title) }
    }

    private func favourite(_ title: String, _ url: String, folder: String = "") -> BookmarkRecord {
        BookmarkRecord(title: title, url: url, folder: folder)
    }

    @Test func favouritesTravelInOrder() {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.data.favourites = [favourite("One", "https://one.example/"), favourite("Two", "https://two.example/"),
                             favourite("Three", "https://three.example/"), favourite("Deep", "https://deep.example/", folder: "Work/Web")]
        a.sync(server)
        b.sync(server)
        #expect(b.titles() == ["One", "Two", "Three"])
        #expect(b.titles(in: "Work/Web") == ["Deep"])
        #expect(Set(b.data.favourites.map(\.id)) == Set(a.data.favourites.map(\.id)))

        // Moving Three to the front rewrites one record, not three.
        let three = a.data.favourites.remove(at: 2)
        a.data.favourites.insert(three, at: 0)
        let changed = a.engine.capture(a.data)
        #expect(changed == 1)
        a.sync(server)
        b.sync(server)
        #expect(b.titles() == ["Three", "One", "Two"])
    }

    @Test func theLaterChangeWinsWhicheverSyncsLast() {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.data.favourites = [favourite("WebKit", "https://webkit.org/")]
        a.sync(server)
        b.sync(server)
        // B changes first, A later; B syncs last but A's change is newer.
        b.data.favourites[0].title = "From B"
        b.engine.capture(b.data, now: Self.soon)
        a.data.favourites[0].title = "From A"
        a.engine.capture(a.data, now: Self.soon + 500)
        a.sync(server)
        b.sync(server)
        a.sync(server)
        #expect(a.titles() == ["From A"])
        #expect(b.titles() == ["From A"])
    }

    @Test func deletionsTravelButLoseToAnUnsentEdit() {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.data.favourites = [favourite("Keep", "https://keep.example/"), favourite("Gone", "https://gone.example/")]
        a.data.readingList = [ReadingListRecord(title: "Article", url: "https://news.example/a")]
        a.sync(server)
        b.sync(server)
        #expect(b.data.readingList.count == 1)

        a.data.favourites.removeAll { $0.title == "Gone" }
        a.data.readingList = []
        a.sync(server)
        b.sync(server)
        #expect(b.titles() == ["Keep"])
        #expect(b.data.readingList.isEmpty)

        // A deletes Keep; B edits it later but hasn't sent the edit. B's edit is newer than the deletion's stamp, so B
        // keeps it and sends it, and A takes the newer edit: Keep comes back.
        a.data.favourites = []
        a.engine.capture(a.data, now: Self.soon)
        b.data.favourites[0].title = "Kept on B"
        b.engine.capture(b.data, now: Self.soon + 500)
        a.sync(server)
        b.sync(server)
        a.sync(server)
        #expect(b.titles() == ["Kept on B"])
        #expect(a.titles() == ["Kept on B"])

        // The other way round: B's unsent edit is older than A's deletion, so the deletion wins everywhere.
        b.data.favourites[0].title = "Edited early"
        b.engine.capture(b.data, now: Self.soon + 1_000)
        a.data.favourites = []
        a.engine.capture(a.data, now: Self.soon + 1_500)
        a.sync(server)
        b.sync(server)
        a.sync(server)
        b.sync(server)
        #expect(a.titles().isEmpty)
        #expect(b.titles().isEmpty)
    }

    @Test func firstSyncMergesWithoutDuplicatesAndRemoteWins() {
        let server = Server()
        var a = Device("a")
        a.data.favourites = [favourite("WebKit", "https://webkit.org/"), favourite("Swift", "https://swift.org/", folder: "Dev")]
        a.data.readingList = [ReadingListRecord(title: "Remote title", url: "https://example.com/read")]
        a.data.settings.homePage = "https://home.example/"
        a.sync(server)

        // B already has data: the same favourite (same address and folder), one only it has, and the same Reading List
        // page under an older title.
        var b = Device("b")
        b.data.favourites = [favourite("WebKit (mine)", "https://webkit.org/"), favourite("Only B", "https://b.example/")]
        b.data.readingList = [ReadingListRecord(title: "Local title", url: "HTTPS://Example.com:443/read#top")]
        b.data.settings.httpsOnly = true
        b.data.settings.showHomeButton = true

        // The summary before anything is sent: what B adds to the space.
        var trial = b
        trial.engine.apply(server.since(0), to: &trial.data)
        trial.engine.capture(trial.data)
        #expect(trial.engine.waitingCounts(trial.data)[SyncEngine.favourites] == 1)
        #expect(trial.engine.waitingCounts(trial.data)[SyncEngine.readingList] == nil)

        b.sync(server)
        a.sync(server)
        #expect(Set(b.data.favourites.map(\.title)) == ["WebKit", "Only B", "Swift"])
        #expect(Set(a.data.favourites.map(\.title)) == Set(b.data.favourites.map(\.title)))
        #expect(b.data.favourites.count == 3)
        #expect(b.data.readingList.map(\.title) == ["Remote title"])
        // A local item without a stamp counts as older than every remote one.
        #expect(b.data.settings.homePage == "https://home.example/")
        #expect(!b.data.settings.httpsOnly && !b.data.settings.showHomeButton)
        #expect(a.data.settings == b.data.settings)
    }

    @Test func settingsMergePerSettingAndRefuseBadValues() {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.sync(server)
        b.sync(server)
        a.data.settings.homePage = "https://a.example/"
        b.data.settings.showFavouritesBar = true
        a.sync(server)
        b.sync(server)
        a.sync(server)
        #expect(a.data.settings.homePage == "https://a.example/" && a.data.settings.showFavouritesBar)
        #expect(b.data.settings.homePage == "https://a.example/" && b.data.settings.showFavouritesBar)

        // A custom engine and the choice of it arrive together.
        a.data.settings.customSearchEngines = [CustomSearchEngine(name: "Kagi", template: "https://kagi.com/search?q={searchTerms}")]
        a.data.settings.customSearchEngineID = a.data.settings.customSearchEngines[0].id
        a.data.settings.searchProvider = nil
        a.sync(server)
        b.sync(server)
        #expect(b.data.settings.searchName == "Kagi")
        a.data.settings.customSearchEngineID = nil
        a.data.settings.searchProvider = .duckDuckGo
        a.sync(server)
        b.sync(server)
        #expect(b.data.settings.searchProvider == .duckDuckGo && b.data.settings.customSearchEngineID == nil)

        // A value that fails the local rules is ignored, and not sent back.
        var settings = BrowserSettings()
        #expect(!SyncSettings.apply("startup.homePage", .string("javascript:alert(1)"), to: &settings))
        #expect(!SyncSettings.apply("privacy.historyRetentionDays", .int(4000), to: &settings))
        #expect(!SyncSettings.apply("search.provider", .string("Yahoo"), to: &settings))
        #expect(!SyncSettings.apply("search.customEngines", .array([.object(["name": .string("Bad"), "template": .string("http://x.example/?q={searchTerms}")])]), to: &settings))
        #expect(settings == BrowserSettings())
        let bad = sealed(collection: SyncEngine.settings, id: a.engine.settingID("startup.homePage"),
                         payload: ["v": .int(1), "changed": .string("9999999999999-0000-z"), "value": .string("file:///etc/passwd")])
        server.post([bad])
        b.sync(server)
        #expect(b.data.settings.homePage == "https://a.example/")
        #expect(b.engine.pendingUploads(maxRecordBytes: 262_144).isEmpty)
    }

    @Test func profileNameAndColourSync() {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.data.profileName = "Work"
        a.data.profileColour = "purple"
        a.sync(server)
        b.sync(server)
        #expect(b.data.profileName == "Work" && b.data.profileColour == "purple")
    }

    private func sealed(collection: String, id: String, payload: [String: JSONValue]) -> SyncAPI.Envelope {
        let box = try! SyncCrypto.seal(JSONValue.object(keyed(payload, collection, id)).canonicalData, key: Self.keys.dataKey,
                                       aad: SyncCrypto.recordAAD(space: Self.space, collection: collection, id: id))
        return SyncAPI.Envelope(space: Self.space, collection: collection, id: id, nonce: box.nonce, ciphertext: box.ciphertext, deleted: false)
    }

    @Test func newerVersionsAndUnknownFieldsAreKept() throws {
        let server = Server()
        let id = UUID().uuidString.lowercased()
        server.post([sealed(collection: SyncEngine.favourites, id: id, payload: [
            "v": .int(2), "changed": .string("1765595700000-0000-other"), "title": .string("Future"), "url": .string("https://future.example/"),
            "folder": .string(""), "position": .string("V"), "icon": .string("star"), "extra": .object(["colour": .string("red")]),
        ])])
        var b = Device("b")
        b.sync(server)
        #expect(b.titles() == ["Future"])
        // Not rewritten until the user changes it...
        #expect(server.records[SyncSpaceState.key(SyncEngine.favourites, id)]?.cursor == 1)

        b.data.favourites[0].title = "Changed"
        b.sync(server)
        let envelope = try #require(server.records[SyncSpaceState.key(SyncEngine.favourites, id)])
        let plain = try SyncCrypto.open(.init(nonce: envelope.nonce!, ciphertext: envelope.ciphertext!), key: Self.keys.dataKey,
                                        aad: SyncCrypto.recordAAD(space: Self.space, collection: SyncEngine.favourites, id: id))
        let payload = try JSONValue.decode(plain)
        // ...then written with the higher version, keeping what this version doesn't know.
        #expect(payload["v"] == .int(2) && payload["title"] == .string("Changed"))
        #expect(payload["icon"] == .string("star") && payload["extra"]?["colour"] == .string("red"))
    }

    @Test func damagedRecordsAreSkippedNeverApplied() {
        let server = Server()
        let id = UUID().uuidString.lowercased()
        var moved = sealed(collection: SyncEngine.favourites, id: id, payload: [
            "v": .int(1), "changed": .string("1765595700000-0000-x"), "title": .string("Moved"), "url": .string("https://x.example/"),
            "folder": .string(""), "position": .string("V")])
        // The server moved it to another id: the AAD no longer matches.
        moved.id = UUID().uuidString.lowercased()
        let script = sealed(collection: SyncEngine.favourites, id: UUID().uuidString.lowercased(), payload: [
            "v": .int(1), "changed": .string("1765595700000-0001-x"), "title": .string("Bad"), "url": .string("javascript:alert(1)")])
        server.post([moved, script])
        var b = Device("b")
        let result = b.sync(server)
        #expect(result.skipped == 1)
        #expect(b.data.favourites.isEmpty)
        // The refused one is held, not deleted for being absent here.
        #expect(b.engine.capture(b.data) == 0)
        #expect(b.engine.state.records.values.contains { $0.held && !$0.deleted && $0.collection == SyncEngine.favourites })
    }

    /// Spec 7.7: a full resync never drops local data because the server lacks it (a server could delete anything by
    /// leaving it out); it sends it again, with its stamp. Deletions the server lacks are remembered, so it can't bring the
    /// items back afterwards.
    @Test func fullResyncSendsAgainWhatTheServerNoLongerHas() throws {
        var a = Device("a")
        a.data.favourites = [favourite("Old", "https://old.example/"), favourite("Fresh", "https://fresh.example/"),
                             favourite("Deleted", "https://deleted.example/")]
        a.data.settings.homePage = "https://home.example/"
        let server = Server()
        a.sync(server)
        a.data.favourites.removeLast()
        a.sync(server)
        let old = SyncSpaceState.key(SyncEngine.favourites, a.data.favourites[0].id.uuidString.lowercased())
        let stamp = try #require(a.engine.state.records[old]).changed
        let home = SyncSpaceState.key(SyncEngine.settings, a.engine.settingID("startup.homePage"))
        // The server "lost" everything but Fresh, deletions included.
        server.records = server.records.filter { $0.value.collection == SyncEngine.favourites && $0.key != old && !$0.value.deleted }
        a.data.favourites.append(favourite("New here", "https://new.example/"))
        a.engine.capture(a.data)
        a.engine.reconcile(seen: Set(server.records.keys))
        #expect(a.titles() == ["Old", "Fresh", "New here"])
        #expect(a.engine.state.records.values.filter(\.deleted).count == 1)
        let uploads = a.engine.pendingUploads(maxRecordBytes: 262_144)
        #expect(Set(uploads.map(\.key)).isSuperset(of: [old, home]))
        #expect(uploads.first { $0.key == old }?.changed == stamp)
        server.post(uploads.map(\.envelope))
        a.engine.markUploaded(uploads)
        var b = Device("b")
        b.sync(server)
        #expect(b.titles() == ["Old", "Fresh", "New here"] && b.data.settings.homePage == "https://home.example/")
    }

    // MARK: Authenticated deletions (spec 5.1)

    private func tombstone(collection: String, id: String, changed: String, key: Data = SyncMergeTests.keys.dataKey) -> SyncAPI.Envelope {
        let box = try! SyncCrypto.seal(SyncEngine.tombstone(changed).canonicalData, key: key,
                                       aad: SyncCrypto.recordAAD(space: Self.space, collection: collection, id: id))
        return SyncAPI.Envelope(space: Self.space, collection: collection, id: id, nonce: box.nonce, ciphertext: box.ciphertext, deleted: true)
    }

    @Test func aServerCannotDeleteByItself() throws {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.data.favourites = [favourite("Fav", "https://fav.example/")]
        a.data.readingList = [ReadingListRecord(title: "Article", url: "https://news.example/a")]
        a.data.addresses = [AddressCard(givenName: "Ada", city: "London")]
        a.sync(server)
        b.data.addresses = []
        b.sync(server)
        let fav = a.data.favourites[0].id.uuidString.lowercased()
        let article = try #require(a.engine.readingListID("https://news.example/a"))
        let card = a.data.addresses![0].id.uuidString.lowercased()
        let late = "9999999999999-0000-server"
        // Deletions without ciphertext, with another key's, with another record's, or a live record's ciphertext
        // under a deletion flag: all ignored and counted as skipped.
        var flipped = try #require(server.records[SyncSpaceState.key(SyncEngine.addresses, card)])
        flipped.deleted = true
        var moved = tombstone(collection: SyncEngine.favourites, id: UUID().uuidString.lowercased(), changed: late)
        moved.id = fav
        // A tombstone under a live flag is refused too: the payload decides, and must agree.
        var unflagged = tombstone(collection: SyncEngine.readingList, id: article, changed: late)
        unflagged.deleted = false
        for forged in [SyncAPI.Envelope(space: Self.space, collection: SyncEngine.favourites, id: fav, nonce: nil, ciphertext: nil, deleted: true),
                       tombstone(collection: SyncEngine.readingList, id: article, changed: late, key: SyncCrypto.random(32)),
                       moved, flipped, unflagged] {
            server.post([forged])
            #expect(b.sync(server).skipped == 1)
        }
        #expect(b.titles() == ["Fav"] && b.data.readingList.count == 1 && b.data.addresses?.count == 1)
    }

    @Test func authenticDeletionsWinOnlyWithANewerStamp() throws {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.data.favourites = [favourite("Fav", "https://fav.example/")]
        a.sync(server, now: Self.soon)
        b.sync(server)
        let fav = a.data.favourites[0].id.uuidString.lowercased()
        let key = SyncSpaceState.key(SyncEngine.favourites, fav)
        // A replayed or old deletion loses to the newer version here, which is sent again.
        server.post([tombstone(collection: SyncEngine.favourites, id: fav, changed: "1000000000000-0000-old")])
        b.sync(server)
        #expect(b.titles() == ["Fav"])
        #expect(server.records[key]?.deleted == false)
        // A newer authentic deletion applies.
        server.post([tombstone(collection: SyncEngine.favourites, id: fav, changed: Self.stamp(Self.soon + 2_000, "a"))])
        b.sync(server)
        #expect(b.titles().isEmpty)
        #expect(b.engine.state.records[key]?.deleted == true && b.engine.state.records[key]?.changed == Self.stamp(Self.soon + 2_000, "a"))
        // An older live version after it loses too; the device sends its deletion again.
        server.post([sealed(collection: SyncEngine.favourites, id: fav, payload: [
            "v": .int(1), "changed": .string(Self.stamp(Self.soon + 1_000, "x")), "title": .string("Back"), "url": .string("https://fav.example/"),
            "folder": .string(""), "position": .string("V")])])
        b.sync(server)
        #expect(b.titles().isEmpty && server.records[key]?.deleted == true)
        // Deletions this device sends are tombstones, with their stamp.
        let sent = try #require(server.records[key])
        let plain = try SyncCrypto.open(.init(nonce: try #require(sent.nonce), ciphertext: try #require(sent.ciphertext)), key: Self.keys.dataKey,
                                        aad: SyncCrypto.recordAAD(space: Self.space, collection: SyncEngine.favourites, id: fav))
        #expect(try JSONValue.decode(plain) == SyncEngine.tombstone(Self.stamp(Self.soon + 2_000, "a"), version: 2))
    }

    @Test func historyDeletionsMustBeAuthentic() {
        let server = Server()
        var a = Device("a"), b = Device("b")
        let visit = HistoryRecord(url: "https://visit.example/", title: "Visit", visited: Date().addingTimeInterval(-60))
        let id = visit.id.uuidString.lowercased()
        server.post(SyncEngine.seal([(SyncEngine.history, id, .object(["v": .int(1), "changed": .string(Self.stamp(Self.soon, "a")),
                                                                        "url": .string(visit.url), "title": .string(visit.title),
                                                                        "visited": .string(SyncEngine.isoDate(visit.visited))]))],
                                    space: Self.space, keys: Self.keys, maxRecordBytes: 262_144))
        b.sync(server)
        #expect(b.data.history.map(\.url) == ["https://visit.example/"])
        server.post([SyncAPI.Envelope(space: Self.space, collection: SyncEngine.history, id: id, nonce: nil, ciphertext: nil, deleted: true)])
        #expect(b.sync(server).skipped == 1)
        #expect(b.data.history.count == 1)
        // A device's own deletion goes as a tombstone, which others apply.
        a.engine.historyDeleted([visit.id])
        let tombstones = SyncEngine.seal(a.engine.historyTombstones(a.engine.pendingHistoryDeletions), space: Self.space, keys: Self.keys,
                                         maxRecordBytes: 262_144)
        #expect(tombstones.isEmpty)  // A never knew the visit, so it has nothing to delete
        server.post([tombstone(collection: SyncEngine.history, id: id, changed: Self.stamp(Self.soon, "a"))])
        b.sync(server)
        #expect(b.data.history.isEmpty)
    }

    @Test func fractionalIndexesStayBetween() {
        let alphabet = Array("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz")
        var generator = SystemRandomNumberGenerator()
        for _ in 0..<2000 {
            let a = String((0..<Int.random(in: 0...4, using: &generator)).map { _ in alphabet.randomElement(using: &generator)! })
            let b = String((0..<Int.random(in: 1...4, using: &generator)).map { _ in alphabet.randomElement(using: &generator)! })
            let (low, high) = a.utf8.lexicographicallyPrecedes(b.utf8) ? (a, b) : (b, a)
            guard low != high else { continue }
            if let key = FractionalIndex.between(low.isEmpty ? nil : low, high) {
                #expect(low.utf8.lexicographicallyPrecedes(key.utf8) && key.utf8.lexicographicallyPrecedes(high.utf8), "\(low) < \(key) < \(high)")
            } else {
                #expect(high == low + "0" || (low.isEmpty && high == "0"), "no key between \(low) and \(high)")
            }
            let after = FractionalIndex.between(high, nil)!
            #expect(high.utf8.lexicographicallyPrecedes(after.utf8))
        }
        let even = FractionalIndex.evenlySpaced(1000)
        #expect(even.count == 1000 && even == even.sorted() && Set(even).count == 1000)
        #expect(FractionalIndex.between("a", "a") == nil)
        #expect(FractionalIndex.between("a!", "b") == nil)
    }

    @Test func aDeletionAndAnUpdateInOneBatchHitTheRightFavourites() {
        let server = Server()
        var a = Device("a"), b = Device("b")
        a.data.favourites = (0..<5).map { favourite("F\($0)", "https://f\($0).example/") }
        a.sync(server)
        b.sync(server)
        a.data.favourites.removeFirst(2)
        a.data.favourites[a.data.favourites.count - 1].title = "Renamed"
        a.sync(server)
        b.sync(server)
        #expect(b.titles() == ["F2", "F3", "Renamed"])
    }

    @Test func recordsTooLargeForTheServerWaitAndAreCounted() {
        var a = Device("a")
        a.data.favourites = [favourite(String(repeating: "x", count: 300_000), "https://big.example/"), favourite("Small", "https://small.example/")]
        a.engine.capture(a.data)
        #expect(a.engine.tooLarge(maxRecordBytes: 262_144) == 1)
        let uploads = a.engine.pendingUploads(maxRecordBytes: 262_144)
        #expect(!uploads.isEmpty && uploads.allSatisfy { ($0.envelope.ciphertext?.count ?? 0) <= 262_144 })
        a.engine.markUploaded(uploads)
        #expect(a.engine.state.records.values.filter(\.dirty).count == 1)
    }
}
