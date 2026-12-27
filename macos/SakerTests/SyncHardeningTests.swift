import Foundation
import Testing
@testable import Saker

/// A hostile server or linked device, without a network (0.1.2 scan).
struct SyncHardeningTests {
    typealias Server = SyncMergeTests.Server
    typealias Peer = SyncCollectionsTests.Peer
    static let base = SyncCollectionsTests.base

    private func envelope(_ collection: String, _ id: String, _ payload: [String: JSONValue], device: String? = nil) throws -> SyncAPI.Envelope {
        try SyncCollectionsTests.envelope(collection, id, payload, device: device)
    }

    // MARK: Deleted things stay deleted (F46, F53, F62, F271)

    @Test func aDeletedVisitCannotBeReplayed() throws {
        let server = Server()
        var a = Peer("a"), b = Peer("b")
        let visit = a.visit("https://private.example/", minutesAgo: 30)
        a.sync(server, now: Self.base)
        b.sync(server, now: Self.base + 100)
        let key = SyncSpaceState.key(SyncEngine.history, visit.id.uuidString.lowercased())
        let old = try #require(server.records[key])

        a.data.history = []
        a.engine.historyDeleted([visit.id])
        a.sync(server, now: Self.base + 200)
        b.sync(server, now: Self.base + 300)
        #expect(b.data.history.isEmpty)
        // The state file keeps the deletion too.
        a.engine.state = try JSONDecoder().decode(SyncSpaceState.self, from: JSONEncoder().encode(a.engine.state))

        server.post([old])
        a.download(server, now: Self.base + 400)
        b.download(server, now: Self.base + 400)
        #expect(a.data.history.isEmpty && b.data.history.isEmpty)
        // The deletion is sent again.
        a.upload(server, now: Self.base + 500)
        #expect(server.records[key]?.deleted == true)
        // A visit that is back here for another reason (a restored profile folder) stays, and isn't sent.
        a.sync(server, now: Self.base + 550)
        a.data.history = [visit]
        a.sync(server, now: Self.base + 600)
        #expect(a.data.history == [visit] && server.records[key]?.deleted == true)
    }

    @Test func deletedVisitsAreBounded() {
        var state = SyncHistoryState()
        let first = UUID(), last = UUID()
        state.rememberDeleted(first, at: 0)
        for i in 1..<SyncHistoryState.maxDeleted { state.rememberDeleted(UUID(), at: Int64(i)) }
        #expect(state.deleted[first] != nil && state.deleted.count == SyncHistoryState.maxDeleted)
        state.rememberDeleted(last, at: 1_000_000)
        #expect(state.deleted[first] == nil && state.deleted[last] != nil && state.deleted.count < SyncHistoryState.maxDeleted)
    }

    @Test func aFullReadWithoutADeletionDoesNotForgetIt() throws {
        let server = Server()
        var a = Peer("a")
        a.data.addresses = [AddressCard(givenName: "Ada", city: "London")]
        a.sync(server, now: Self.base)
        let key = try #require(server.records.keys.first { $0.hasPrefix(SyncEngine.addresses) }), old = try #require(server.records[key])
        a.data.addresses = []
        a.sync(server, now: Self.base + 100)
        // The server leaves the deletion out of a full read, then serves the address again.
        a.engine.reconcile(seen: Set(server.records.keys).subtracting([key]))
        #expect(a.engine.state.records[key]?.deleted == true)
        server.post([old])
        a.sync(server, now: Self.base + 200)
        #expect(a.data.addresses == [] && server.records[key]?.deleted == true)
    }

    @Test func aWideClearOutlivesManyShortOnes() {
        func stamp(_ i: Int64) -> String { SyncClock.Stamp(millis: 1_800_000_000_000 + i, counter: 0, device: "a").text }
        var state = SyncHistoryState()
        state.remember(.init(after: 0, before: 1_700_000_000, changed: stamp(0)))
        for i in 1...Int64(SyncHistoryState.maxClears + 100) {
            state.remember(.init(after: 1_700_000_000 + i * 100, before: 1_700_000_050 + i * 100, changed: stamp(i)))
        }
        #expect(state.clears.count == SyncHistoryState.maxClears)
        #expect(state.isCleared(1_600_000_000, stamp: "1700000000000-0000-b"))
        // A newer range that holds the earlier ones replaces them, and an older one inside it adds nothing.
        let all = SyncHistoryState.Clear(after: 0, before: 1_790_000_000, changed: stamp(1_000_000))
        state.remember(all)
        state.remember(.init(after: 5, before: 6, changed: stamp(1)))
        #expect(state.clears == [all])
    }

    // MARK: Dates and ranges (F50, F96)

    @Test func impossibleDatesAreClampedNotFatal() {
        for value in [1e300, -1e300, .infinity, -.infinity, .nan] {
            let date = Date(timeIntervalSince1970: value)
            #expect((-62_135_596_800...253_402_300_799).contains(SyncEngine.seconds(date)))
            #expect((-62_135_596_800...253_402_300_799).contains(SyncEngine.seconds(date, .up)))
            _ = SyncEngine.isoDate(date)
        }
        var a = Peer("a")
        a.engine.historyCleared(after: Date(timeIntervalSince1970: 1e297), before: Date())
        #expect(a.engine.historyState.clears.isEmpty)
        a.engine.historyCleared(after: Date(timeIntervalSince1970: -1e300), before: Date())
        #expect(a.engine.historyState.clears.first?.after == 0)
        #expect(SyncEngine.seconds(Date(timeIntervalSince1970: 10.5)) == 10 && SyncEngine.seconds(Date(timeIntervalSince1970: 10.5), .up) == 11)
    }

    @Test func aClearThatReachesIntoTheFutureIsRefused() throws {
        let server = Server()
        var b = Peer("b")
        _ = b.visit("https://kept.example/", minutesAgo: 5)
        server.post([try envelope(SyncEngine.settings, b.engine.historyClearID,
                                  ["after": .string("1970-01-01T00:00:00Z"), "before": .string("9999-12-31T00:00:00Z")])])
        b.sync(server, now: Self.base)
        #expect(b.urls == ["https://kept.example/"] && b.engine.historyState.clears.isEmpty)

        // One an earlier version stored is dropped when the state file is read; an ordinary one stays.
        var state = SyncHistoryState()
        let good = SyncHistoryState.Clear(after: 0, before: 1_700_000_000, changed: "1700000000500-0000-a")
        state.clears = [.init(after: 0, before: 253_000_000_000, changed: "1700000000000-0000-x"),
                        .init(after: 0, before: 9_000_000_000, changed: "9999999999999-9999-x"), good]
        #expect(try JSONDecoder().decode(SyncHistoryState.self, from: JSONEncoder().encode(state)).clears == [good])
    }

    // MARK: Addresses and titles (F270, F53)

    @Test func receivedAddressesShowTheirRealHost() throws {
        #expect(SyncEngine.receivedURL("https://a.example/?q=a|b#x") == "https://a.example/?q=a|b#x")
        let fake = "https://\u{0430}pple.com/"
        #expect(SyncEngine.receivedURL(fake)?.contains("xn--") != false)
        #expect(SyncEngine.receivedURL("https://a.example/\u{202E}txt")?.unicodeScalars.contains { $0.value > 0x7E } != true)
        #expect(SyncEngine.receivedURL("javascript:alert(1)") == nil)

        let server = Server()
        var b = Peer("b")
        let probe = b.engine
        server.post([
            try envelope(SyncEngine.tabs, probe.tabsID(for: "evil"), ["deviceName": .string("Evil"),
                         "windows": .array([.object(["tabs": .array([.object(["title": .string("Apple"), "url": .string(fake)])])])])], device: "evil"),
            try envelope(SyncEngine.history, UUID().uuidString.lowercased(), ["url": .string(fake), "title": .string("a\u{202E}b"),
                                                                              "visited": .string(SyncEngine.isoDate(Date()))]),
            try envelope(SyncEngine.favourites, UUID().uuidString.lowercased(), ["url": .string(fake), "title": .string("a\u{202E}b"),
                                                                                 "folder": .string("F\u{202E}"), "position": .string("V")]),
        ])
        b.sync(server, now: Self.base)
        let shown = b.engine.otherDevices().flatMap { $0.windows.flatMap { $0 } }.map(\.url) + b.urls + b.data.favourites.map(\.url)
        #expect(shown.allSatisfy { $0.utf8.allSatisfy { $0 < 0x7F } })
        #expect(b.data.history.allSatisfy { $0.title == "ab" } && b.data.favourites.allSatisfy { $0.title == "ab" && $0.folder == "F" })
        // Nothing is sent back for having been cleaned.
        #expect(b.engine.capture(b.data, now: Self.base + 100) == 0)
    }

    // MARK: Floods (F86, F93, F272)

    @Test func madeUpDevicesAreCapped() throws {
        let server = Server()
        var b = Peer("b")
        let tabs = JSONValue.array((0..<400).map { .object(["title": .string("T"), "url": .string("https://t.example/\($0)")]) })
        server.post(try (0..<80).map { i in
            try envelope(SyncEngine.tabs, b.engine.tabsID(for: "evil\(i)"), ["deviceName": .string("E\(i)"),
                         "windows": .array([.object(["tabs": tabs])])], device: "evil\(i)")
        })
        b.sync(server, now: Self.base)
        let devices = b.engine.otherDevices()
        #expect(devices.count <= SyncEngine.maxRemoteDevices)
        #expect(devices.reduce(0) { $0 + $1.windows.reduce(0) { $0 + $1.count } } == SyncEngine.maxRemoteTabsInAll)
    }

    @Test func recordsPastTheLimitAreHeldNotDeleted() throws {
        let server = Server()
        var b = Peer("b")
        let limit = try #require(SyncEngine.maxItems[SyncEngine.addresses])
        b.data.addresses = (0..<limit - 1).map { AddressCard(givenName: "Local \($0)") }
        server.post(try (0..<5).map { try envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .string("Remote \($0)")]) })
        #expect(b.engine.overLimit(b.data) == 0)
        b.sync(server, now: Self.base)
        #expect(b.data.addresses?.count == limit && b.engine.overLimit(b.data) == 4)
        b.sync(server, now: Self.base + 100)
        #expect(!server.records.values.contains { $0.deleted })
    }

    @Test func manyReadingListRecordsApplyQuickly() throws {
        let peer = Peer("b")
        var engine = peer.engine, data = peer.data
        let records: [SyncEngine.Opened] = (0..<4_000).map { i in
            let url = "https://read.example/\(i)", id = engine.readingListID(url)!
            return .init(envelope: .init(space: SyncMergeTests.space, collection: SyncEngine.readingList, id: id, nonce: nil, ciphertext: nil, deleted: false),
                         payload: .object(["v": .int(1), "changed": .string("1765595700000-0000-x"), "url": .string(url), "title": .string("T"),
                                                "key": .string(url)]))
        }
        let start = Date()
        _ = engine.apply(records, to: &data)
        // Searching the list with an HMAC for each took minutes at this size.
        #expect(Date().timeIntervalSince(start) < 10)
        #expect(data.readingList.count == 4_000)
        // Deletions, an update and a new one in one batch.
        func record(_ i: Int, _ payload: [String: JSONValue], deleted: Bool = false) -> SyncEngine.Opened {
            var fields = payload
            fields["v"] = .int(1)
            fields["changed"] = .string("1765595800000-0000-x")
            fields["key"] = .string("https://read.example/\(i)")
            let id = engine.readingListID("https://read.example/\(i)")!
            return .init(envelope: .init(space: SyncMergeTests.space, collection: SyncEngine.readingList, id: id, nonce: nil, ciphertext: nil, deleted: deleted),
                         payload: .object(fields))
        }
        let batch = [record(0, ["deleted": .bool(true)], deleted: true), record(2, ["deleted": .bool(true)], deleted: true),
                     record(3, ["url": .string("https://read.example/3"), "title": .string("New")]),
                     record(4_000, ["url": .string("https://read.example/4000"), "title": .string("Added")])]
        _ = engine.apply(batch, to: &data)
        #expect(data.readingList.count == 3_999 && data.readingList.last?.title == "Added")
        #expect(data.readingList.prefix(2).map(\.url) == ["https://read.example/1", "https://read.example/3"] && data.readingList[1].title == "New")
    }

    // MARK: Keys (F44)

    @Test func impossibleRotationTimesAreTakenOver() throws {
        let now = SyncSession.nowMillis
        func waiting(_ started: Int64) -> Bool {
            var bundle = SyncBundle()
            let space = bundle.addSpace()
            bundle.startRotation(device: "x", linked: space, now: started)
            return bundle.shouldFinishRotation(of: space, device: "me", lastSettled: now - 60_000, now: now)
        }
        #expect(waiting(.min) && waiting(.max) && waiting(-1) && waiting(now + 3_600_000) && waiting(now - SyncBundle.rotationTakeover))
        #expect(!waiting(now) && !waiting(now - 60_000) && !waiting(now + 60_000))

        var bundle = SyncBundle()
        _ = bundle.addSpace()
        let key = SyncCrypto.random(32), sealed = try bundle.seal(masterKey: key, revision: .max)
        #expect(throws: SyncError.damagedBundle) { try SyncBundle.open(sealed, masterKey: key, version: 2) }
    }

    // MARK: Wire limits (F40, F45, F55)

    @Test func serverLimitsAreClamped() throws {
        func limits(_ batch: String) throws -> SyncAPI.Info.Limits {
            try JSONDecoder().decode(SyncAPI.Info.Limits.self, from: Data(#"{"recordBytes":262144,"batchRecords":500,"batchBytes":\#(batch),"accountBytes":9223372036854775807}"#.utf8))
        }
        #expect(try limits("9223372036854775807").batchBytes == 64 << 20)
        #expect(try limits("4194304").batchBytes == 4_194_304)
        #expect(throws: (any Error).self) { try limits("0") }
        #expect(throws: (any Error).self) { try limits("-5") }
    }

    @Test func overlongRecordNamesAreRefused() throws {
        func decode(_ id: String, _ collection: String) throws {
            _ = try JSONDecoder().decode(SyncAPI.Envelope.self, from: JSONSerialization.data(withJSONObject: ["space": "s", "collection": collection, "id": id]))
        }
        try decode(String(repeating: "a", count: 64), "favourites")
        #expect(throws: (any Error).self) { try decode(String(repeating: "a", count: 65), "favourites") }
        #expect(throws: (any Error).self) { try decode("a", String(repeating: "a", count: 33)) }
    }

    @Test func readingStopsWhateverTheServerSays() throws {
        func page(_ records: Int, cursor: Int64, more: Bool = true) -> SyncAPI.RecordsPage {
            .init(records: (0..<records).map { .init(space: "s", collection: "c", id: "\($0)", nonce: nil, ciphertext: Data(count: 100), deleted: false) },
                  cursor: cursor, more: more, bundleRevision: 1, oldest: 0)
        }
        var limit = SyncReadLimit()
        try limit.take(page(0, cursor: 0, more: false), since: 5)
        #expect(throws: SyncError.badResponse) { try limit.take(page(0, cursor: 6), since: 5) }
        #expect(throws: SyncError.badResponse) { try limit.take(page(1, cursor: 5), since: 5) }
        limit = SyncReadLimit(maxRecords: 3)
        try limit.take(page(3, cursor: 1), since: 0)
        #expect(throws: SyncError.tooMuchData) { try limit.take(page(1, cursor: 2), since: 1) }
        limit = SyncReadLimit(maxBytes: 300)
        #expect(throws: SyncError.tooMuchData) { try limit.take(page(3, cursor: 1), since: 0) }
        limit = SyncReadLimit()
        for i in 0..<Int64(SyncReadLimit.pages) { try limit.take(page(1, cursor: i + 1), since: i) }
        #expect(throws: SyncError.tooMuchData) { try limit.take(page(1, cursor: 20_001), since: 20_000) }
    }

    // MARK: Certificates (F54, F110, F265, F274)

    @Test func anInvitesPinIsForItsOwnServerAndMustMatch() throws {
        let pin = String(repeating: "ab", count: 32), other = String(repeating: "cd", count: 32)
        let invite = try #require(SyncInviteLink("saker-sync://join?server=https://nas.local:8443&invite=X&pin=sha256/\(pin)"))
        let good = SyncCertificate(spkiSHA256: pin, subject: "nas.local", validUntil: nil)
        let bad = SyncCertificate(spkiSHA256: other, subject: "nas.local", validUntil: nil)
        let elsewhere = try SyncServerAddress.parse("https://mine.local:8443")
        for trusted in [true, false] {
            #expect(SyncServerAddress.check(invite.server, presented: good, trusted: trusted, invite: invite) == .use(.init(url: invite.server, pin: pin)))
            #expect(SyncServerAddress.check(invite.server, presented: bad, trusted: trusted, invite: invite) == .refuse)
        }
        #expect(SyncServerAddress.check(elsewhere, presented: good, trusted: false, invite: invite) == .ask)
        #expect(SyncServerAddress.check(elsewhere, presented: good, trusted: true, invite: invite) == .use(.init(url: elsewhere, pin: nil)))
        let unpinned = try #require(SyncInviteLink("saker-sync://join?server=https://nas.local:8443&invite=X"))
        #expect(SyncServerAddress.check(invite.server, presented: bad, trusted: false, invite: unpinned) == .ask)
    }

    @Test func aCertificatesSubjectIsOneShortLine() {
        let subject = SyncCertificate(spkiSHA256: "", subject: "nas.local\n\u{202E}Saker compared this: " + String(repeating: "x", count: 500), validUntil: nil).subject
        #expect(subject.count <= 64 && !SyncEngine.hasControlCharacters(subject) && subject.hasPrefix("nas.local"))
        #expect(SyncCertificate(spkiSHA256: "", subject: "\n", validUntil: nil).subject == "Unknown")
    }

    // MARK: Device names (F67)

    @Test @MainActor func theServerIsNotToldTheProfilesName() {
        #expect(SyncManager.deviceName("My Mac", suffix: "profile 2") == "My Mac (profile 2)")
        #expect(SyncManager.deviceName("My\u{0007} Mac", suffix: nil) == "My Mac")
        if ActiveProfile.shared.showsName { #expect(!SyncManager.serverDeviceName.contains("(" + ActiveProfile.shared.name + ")")) }
    }
}

/// The same against a session and a made-up server.
@MainActor struct SyncHostileServerTests {
    private let base = SyncSessionTests()
    private static let passphrase = "a passphrase for the session tests"

    @Test func emptyPagesWithoutEndAreRefused() async throws {
        let fixture = try base.fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await base.signedIn(fixture, profile: .init())
        fixture.server.recordsReply = { since in ["records": [], "cursor": since + 1, "more": true, "bundleRevision": 1, "oldest": 0] }
        await #expect(throws: SyncError.badResponse) { try await session.sync() }
        await #expect(throws: SyncError.badResponse) { _ = try await session.prepareFirstSync() }
        await #expect(throws: SyncError.badResponse) { _ = try await session.spaces() }
    }

    @Test func anEndlessKeyRefusalIsReported() async throws {
        let fixture = try base.fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await base.signedIn(fixture, profile: .init())
        try await session.beginRotation()
        let server = fixture.server
        server.raw = { [unowned server] request in
            guard request.httpMethod == "PUT", request.url?.path == "/v2/bundle" else { return nil }
            var body = server.bundle
            body["error"] = "conflict"
            return (409, ["Content-Type": "application/json"], try! JSONSerialization.data(withJSONObject: body))
        }
        await #expect(throws: SyncError.rotationUnfinished) { try await session.sync() }
        // Once the server lets it, it finishes without an error.
        server.raw = nil
        try await session.sync()
        #expect(try base.keys(session).dataKeyNext == nil)
    }

    @Test func aSyncWaitingItsTurnCanBeCancelled() async throws {
        let fixture = try base.fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await base.signedIn(fixture, profile: .init())
        fixture.server.delay = 1
        let first = Task { try await session.sync() }
        try await Task.sleep(for: .milliseconds(50))
        let second = Task { try await session.sync() }
        try await Task.sleep(for: .milliseconds(50))
        let start = Date()
        second.cancel()
        let outcome = await second.result
        #expect(throws: SyncError.cancelled) { try outcome.get() }
        #expect(Date().timeIntervalSince(start) < 0.5)
        // The next one still gets its turn.
        _ = try await first.value
        fixture.server.delay = 0
        try await session.sync()
    }

    @Test func leavingDoesNotWaitForTheServer() async throws {
        let fixture = try base.fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await base.signedIn(fixture, profile: .init())
        fixture.server.delay = 30
        let running = Task { try await session.sync() }
        try await Task.sleep(for: .milliseconds(50))
        let start = Date()
        let tellServer = session.leave()
        #expect(session.link == nil && session.engine == nil)
        let outcome = await running.result
        #expect(throws: SyncError.cancelled) { try outcome.get() }
        #expect(Date().timeIntervalSince(start) < 20)
        fixture.server.delay = 0
        await tellServer()
    }

    /// F269: a command to clear history, or a shorter history limit, held back until after the first sync's summary.
    @Test(arguments: ["history-clear", "privacy.historyRetentionDays"], [true, false])
    func aLateHistoryRemovalAsksFirst(command: String, keep: Bool) async throws {
        let fixture = try base.fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let old = HistoryRecord(url: "https://old.example/", title: "Old", visited: Date().addingTimeInterval(-40 * 86_400))
        let profile = SyncSessionTests.MemoryProfile()
        profile.data.history = [old]
        let session = try await base.signedIn(fixture, profile: profile)
        let joined = try #require(session.state?.joined)

        /// Another device's command, authentic and made at `made`.
        func deliver(made: Int64) throws -> String {
            let engine = try #require(session.engine)
            let changed = SyncClock.Stamp(millis: made, counter: 0, device: "other").text
            var payload: [String: JSONValue] = ["v": .int(1), "changed": .string(changed)]
            if command == "history-clear" {
                payload["after"] = .string("1970-01-01T00:00:00Z")
                payload["before"] = .string(SyncEngine.isoDate(Date(timeIntervalSince1970: Double(made / 1000))))
            } else {
                payload["value"] = .int(30)
            }
            let sealed = SyncEngine.seal([(collection: SyncEngine.settings, id: engine.settingID(command), payload: JSONValue.object(keyed(payload, SyncEngine.settings, engine.settingID(command), idKey: engine.keys.currentIDKey)))],
                                         space: engine.space, keys: engine.keys, maxRecordBytes: .max)
            for envelope in sealed {
                var record = try #require(JSONSerialization.jsonObject(with: JSONEncoder().encode(envelope)) as? [String: Any])
                fixture.server.cursor += 1
                record["cursor"] = fixture.server.cursor
                fixture.server.records.removeAll { $0["id"] as? String == envelope.id }
                fixture.server.records.append(record)
            }
            return changed
        }

        let changed = try deliver(made: joined - 60_000)
        for _ in 0..<2 {
            await #expect(throws: SyncLateRemoval(stamps: [changed], ids: [old.id])) { try await session.sync() }
            #expect(profile.data.history == [old])
        }
        session.answer(SyncLateRemoval(stamps: [changed], ids: [old.id]), keep: keep)
        try await session.sync()
        try await session.sync()
        #expect(profile.data.history.map(\.url) == (keep ? [old.url] : []))
        // Kept visits are new ones: another device may have deleted the old id.
        #expect(!profile.data.history.contains { $0.id == old.id })
        let stored = try fixture.server.records.filter { $0["collection"] as? String == SyncEngine.history }
            .map { (try #require($0["id"] as? String), $0["deleted"] as? Bool) }
        #expect(stored.filter { $0.1 != true }.map(\.0) == profile.data.history.map { $0.id.uuidString.lowercased() })
        #expect(profile.data.settings.historyRetentionDays == (keep || command == "history-clear" ? BrowserSettings().historyRetentionDays : 30))

        // One made after this device joined is an ordinary change.
        profile.data.history = [old]
        _ = try deliver(made: SyncClock.currentMillis() + 1000)
        try await session.sync()
        #expect(profile.data.history.isEmpty || command != "history-clear")
    }

    /// F59, F267: signing in again with another salt sends nothing made from the passphrase until the user agrees.
    @Test func anotherSaltIsRefusedWhenSigningInAgain() async throws {
        let fixture = try base.fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await base.signedIn(fixture, profile: .init())
        #expect(session.link?.salt?.count == SyncCrypto.saltBytes)
        session.forgetToken()
        let kdf = fixture.server.kdf
        fixture.server.kdf = ["salt": Data(repeating: 7, count: 16).base64EncodedString(), "memory": 65536, "iterations": 3]
        let requests = fixture.server.requests
        func signIn(changed: Bool = false) async throws {
            try await session.signIn(server: fixture.address, username: "Tester", passphrase: Self.passphrase, deviceName: "Test Mac", passphraseChanged: changed)
        }
        await #expect(throws: SyncError.passphraseChanged) { try await signIn() }
        #expect(fixture.server.requests == requests + 2)  // Only info and prelogin.
        // Agreed to: it goes on. (This server lets anyone in, but its bundle doesn't open with keys from another salt.)
        await #expect(throws: SyncError.wrongPassphrase) { try await signIn(changed: true) }
        #expect(!session.hasToken)
        // The salt it knows is let through at once.
        fixture.server.kdf = kdf
        try await signIn()
        #expect(session.hasToken)
    }

    @Test func linksWithoutASaltStillRead() throws {
        let text = #"{"server":{"url":"https://nas.local/"},"username":"u","deviceID":"d","deviceName":"Mac","bundleRevision":3}"#
        #expect(try JSONDecoder().decode(SyncLink.self, from: Data(text.utf8)).salt == nil)
    }

    @Test func onlyTheServersNameGoesOutInTheClear() async throws {
        let fixture = try base.fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = SyncSession(file: nil, secretStore: fixture.secrets, secretAccount: "test", local: SyncSessionTests.MemoryProfile())
        try await session.createAccount(server: fixture.address, username: "tester", invite: "INVITE", passphrase: Self.passphrase,
                                        deviceName: "Mac (Job Search)", serverName: "Mac (profile 2)")
        let body = String(decoding: fixture.server.accountRequest, as: UTF8.self)
        #expect(body.contains("profile 2") && !body.contains("Job Search"))
        #expect(session.engine?.deviceName == "Mac (Job Search)")
    }
}

/// The passphrase estimate against what an attacker knows, and spaced-out passwords (F57, F102, F285).
struct PassphraseContextTests {
    private func strength(_ text: String, _ known: [String] = []) -> PassphraseStrength { PassphraseStrength(text, known: known, referenceYear: 2026) }

    @Test func theUsernameIsNoPassphrase() {
        let name = "zebediah.quillfeather@tamarisk-lodge.example"
        #expect(strength(name).acceptable)
        for text in [name, name.uppercased(), "zebediahquillfeather2024!", "Quillfeather.Zebediah.1987", "Z3bediah.Quillf3ather!!",
                     String(name.reversed()), "tamarisk-lodge.example"] {
            let result = strength(text, [name, "nas.tamarisk-lodge.example"])
            #expect(!result.acceptable, "\(text): \(result.bits) bits \(result.matches)")
        }
        #expect(strength(name, [name]).advice?.contains("username") == true)
        // Beside enough else, or absent, it changes nothing.
        #expect(strength("x9#mQ2$vL7pR", [name]).acceptable)
        #expect(strength("quillfeather gravel ottoman quench lilac fjord tundra", [name]).acceptable)
    }

    @Test func spacedOutAndMixedPasswordsAreRefused() {
        for text in ["p*a*s*s*w*o*r*d*1*2*3", "p a s s w o r d 1 2 3", "P-a.s_s-w.o_r-d.1", "a1b2c3d4e5f6g7h8", "p1a2s3s4w5o6r7d8",
                     "1|2|3|4|5|6|7|8|9", "q!w!e!r!t!y!u!i!o!p", "l e t m e i n 2 0 2 4", "i:l:o:v:e:y:o:u:2:0:2:5"] {
            let result = strength(text)
            #expect(!result.acceptable, "\(text): \(result.bits) bits \(result.matches)")
        }
    }
}
