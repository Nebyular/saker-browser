import Foundation
import Testing
@testable import Saker

/// History, open tabs, addresses and the extension list (spec 5.6, 5.7, 5.9, 5.10) between devices, through the
/// in-memory server of SyncMergeTests. No network, files or Keychain.
struct SyncCollectionsTests {
    typealias Server = SyncMergeTests.Server
    static let base: Int64 = SyncClock.currentMillis() + 600_000

    /// A device syncing as SyncSession does: local changes, the server's records, pruning, then history deletions,
    /// new visits and the other records.
    struct Peer {
        var engine: SyncEngine
        var data: SyncLocalData
        var merged = false

        init(_ device: String, name: String = "Mac") {
            engine = SyncEngine(space: SyncMergeTests.space, keys: SyncMergeTests.keys, state: SyncSpaceState(device: device),
                                deviceName: name)
            data = SyncMergeTests.Device.empty()
            data.settings.historyRetentionDays = 0
        }

        @discardableResult
        mutating func download(_ server: Server, now: Int64) -> SyncEngine.ApplyResult {
            if merged { engine.capture(data, now: now) }
            let result = engine.apply(server.since(engine.state.cursor), to: &data)
            if !merged {
                engine.capture(data, now: now)
                merged = true
            }
            engine.pruneHistory(olderThan: engine.spaceRetentionCutoff())
            engine.state.cursor = server.cursor
            return result
        }

        mutating func upload(_ server: Server, now: Int64) {
            let deletions = SyncEngine.seal(engine.historyTombstones(engine.pendingHistoryDeletions, now: now), space: engine.space,
                                            keys: engine.keys, maxRecordBytes: 262_144)
            server.post(deletions)
            engine.historyDeletionsSent(deletions)
            let pending = engine.pendingVisits(data.history, cutoff: SyncEngine.retentionCutoff(data.settings))
            let payloads = engine.visitPayloads(pending, now: now)
            server.post(SyncEngine.seal(payloads.map { (SyncEngine.history, $0.id.uuidString.lowercased(), $0.payload) },
                                        space: engine.space, keys: engine.keys, maxRecordBytes: 262_144))
            engine.visitsUploaded(payloads.map { ($0.id, $0.visited, SyncCrypto.shortDigest($0.payload.canonicalData)) })
            let uploads = engine.pendingUploads(maxRecordBytes: 262_144)
            server.post(uploads.map(\.envelope))
            engine.markUploaded(uploads)
        }

        @discardableResult
        mutating func sync(_ server: Server, now: Int64) -> SyncEngine.ApplyResult {
            let result = download(server, now: now)
            upload(server, now: now)
            return result
        }

        mutating func visit(_ url: String, minutesAgo: Double, title: String = "") -> HistoryRecord {
            let record = HistoryRecord(url: url, title: title.isEmpty ? url : title, visited: Date().addingTimeInterval(-minutesAgo * 60))
            data.history = SyncEngine.mergeVisits(data.history, [record])
            return record
        }

        var urls: [String] { data.history.map(\.url) }
    }

    /// Seals a payload as another device would, for hostile records.
    static func envelope(_ collection: String, _ id: String, _ payload: [String: JSONValue], device: String? = nil) throws -> SyncAPI.Envelope {
        var fields = payload
        fields["v"] = .int(1)
        fields["changed"] = .string(SyncClock.Stamp(millis: base + 50_000, counter: 0, device: device ?? "evil").text)
        let sealed = try SyncCrypto.seal(JSONValue.object(keyed(fields, collection, id)).canonicalData, key: SyncMergeTests.keys.dataKey,
                                         aad: SyncCrypto.recordAAD(space: SyncMergeTests.space, collection: collection, id: id))
        var envelope = SyncAPI.Envelope(space: SyncMergeTests.space, collection: collection, id: id, nonce: sealed.nonce,
                                        ciphertext: sealed.ciphertext, deleted: false)
        envelope.device = device
        return envelope
    }

    // MARK: History

    @Test func visitsTravelInOrderAndDeletionsFollow() {
        let server = Server()
        var a = Peer("a"), b = Peer("b")
        let old = a.visit("https://one.example/", minutesAgo: 180)
        _ = a.visit("https://two.example/", minutesAgo: 120)
        _ = a.visit("https://three.example/", minutesAgo: 10)
        _ = b.visit("https://bee.example/", minutesAgo: 60)
        a.sync(server, now: Self.base)
        b.sync(server, now: Self.base + 100)
        a.sync(server, now: Self.base + 200)
        #expect(b.urls == ["https://one.example/", "https://two.example/", "https://bee.example/", "https://three.example/"])
        #expect(a.urls == b.urls)
        #expect(Set(a.data.history.map(\.id)) == Set(b.data.history.map(\.id)))
        let records = server.records.count

        // Nothing is sent again.
        a.sync(server, now: Self.base + 300)
        b.sync(server, now: Self.base + 400)
        #expect(server.records.count == records)

        // Deleting a visit on B deletes it on A.
        b.data.history.removeAll { $0.id == old.id }
        b.engine.historyDeleted([old.id])
        b.sync(server, now: Self.base + 500)
        a.sync(server, now: Self.base + 600)
        #expect(!a.data.history.contains { $0.id == old.id })
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, old.id.uuidString.lowercased())]?.deleted == true)
        // A newcomer gets what is left.
        var c = Peer("c")
        c.sync(server, now: Self.base + 700)
        #expect(c.data.history.count == 3)
    }

    @Test func clearingHistoryClearsTheRangeEverywhere() throws {
        let server = Server()
        var a = Peer("a"), b = Peer("b"), c = Peer("c")
        _ = a.visit("https://keep-old.example/", minutesAgo: 180)
        let cleared = a.visit("https://cleared.example/", minutesAgo: 120)
        _ = a.visit("https://keep-new.example/", minutesAgo: 10)
        a.sync(server, now: Self.base)
        b.sync(server, now: Self.base + 100)
        c.sync(server, now: Self.base + 200)
        // B has a visit in the range it hasn't sent; C makes one too.
        _ = b.visit("https://unsent.example/", minutesAgo: 90)
        let late = c.visit("https://late.example/", minutesAgo: 100)

        // A clears from 150 to 60 minutes ago.
        let after = Date().addingTimeInterval(-150 * 60), before = Date().addingTimeInterval(-60 * 60)
        a.data.history.removeAll { $0.visited >= after && $0.visited <= before }
        a.engine.historyCleared(after: after, before: before, now: Self.base + 1000)
        a.sync(server, now: Self.base + 1001)
        let command = try #require(server.records[SyncSpaceState.key(SyncEngine.settings, a.engine.historyClearID)])
        let deletion = try #require(server.records[SyncSpaceState.key(SyncEngine.history, cleared.id.uuidString.lowercased())])
        // The deletions go before the command.
        #expect(deletion.deleted && (deletion.cursor ?? 0) < (command.cursor ?? 0))

        // C sends its visit after the command, but made it (stamped it) before seeing it.
        c.upload(server, now: Self.base + 500)

        let result = b.sync(server, now: Self.base + 2000)
        #expect(b.urls == ["https://keep-old.example/", "https://keep-new.example/"])
        #expect(result.removedVisits >= 2)
        // B refused C's late visit and deleted it from sync.
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, late.id.uuidString.lowercased())]?.deleted == true)

        c.sync(server, now: Self.base + 3000)
        #expect(c.urls == ["https://keep-old.example/", "https://keep-new.example/"])
        a.sync(server, now: Self.base + 4000)
        #expect(a.urls == c.urls)
        // A newcomer applies the remembered range to what it has too.
        var d = Peer("d")
        _ = d.visit("https://d-in-range.example/", minutesAgo: 100)
        d.sync(server, now: Self.base + 5000)
        #expect(d.urls == ["https://keep-old.example/", "https://keep-new.example/"])
    }

    @Test func retentionPrunesFromSyncOnlyWithTheSyncedSetting() {
        let server = Server()
        var a = Peer("a"), b = Peer("b")
        let ancient = a.visit("https://ancient.example/", minutesAgo: 200 * 1440)
        _ = a.visit("https://recent.example/", minutesAgo: 10 * 1440)
        a.sync(server, now: Self.base)
        // B starts with the 90-day default; the space keeps everything, and B takes that before pruning.
        b.data.settings.historyRetentionDays = 90
        b.sync(server, now: Self.base + 100)
        #expect(b.data.settings.historyRetentionDays == 0)
        #expect(b.data.history.count == 2)
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, ancient.id.uuidString.lowercased())]?.deleted == false)

        // A keeps 30 days now: the old visit goes from sync, and from B.
        a.data.settings.historyRetentionDays = 30
        a.data.history.removeAll { $0.id == ancient.id }
        a.sync(server, now: Self.base + 200)
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, ancient.id.uuidString.lowercased())]?.deleted == true)
        b.sync(server, now: Self.base + 300)
        #expect(b.data.settings.historyRetentionDays == 30)
        #expect(b.urls == ["https://recent.example/"])
        // Visits older than the setting aren't sent.
        _ = b.visit("https://too-old.example/", minutesAgo: 40 * 1440)
        let count = server.records.count
        b.sync(server, now: Self.base + 400)
        #expect(server.records.count == count)
    }

    @Test func hostileVisitsAreRefused() throws {
        let server = Server()
        var b = Peer("b")
        let now = SyncEngine.isoDate(Date())
        server.post([
            try Self.envelope(SyncEngine.history, UUID().uuidString.lowercased(), ["url": .string("javascript:alert(1)"), "title": .string("x"), "visited": .string(now)]),
            try Self.envelope(SyncEngine.history, UUID().uuidString.lowercased(), ["url": .string("https://user:pw@evil.example/"), "visited": .string(now)]),
            try Self.envelope(SyncEngine.history, "not-a-uuid", ["url": .string("https://ok.example/"), "visited": .string(now)]),
            try Self.envelope(SyncEngine.history, UUID().uuidString, ["url": .string("https://upper.example/"), "visited": .string(now)]),
            try Self.envelope(SyncEngine.history, UUID().uuidString.lowercased(), ["url": .string("https://no-time.example/")]),
            try Self.envelope(SyncEngine.history, UUID().uuidString.lowercased(),
                              ["url": .string("https://" + String(repeating: "a", count: 9000) + ".example/"), "visited": .string(now)]),
            try Self.envelope(SyncEngine.history, UUID().uuidString.lowercased(),
                              ["url": .string("https://fine.example/"), "title": .string(String(repeating: "t", count: 10_000)), "visited": .string(now)]),
        ])
        b.sync(server, now: Self.base)
        #expect(b.urls == ["https://fine.example/"])
        #expect(b.data.history.first?.title.count == 4096)
        // A bad history-clear command clears nothing.
        server.post([try Self.envelope(SyncEngine.settings, b.engine.historyClearID,
                                       ["after": .string(now), "before": .string("2001-01-01T00:00:00Z")])])
        b.sync(server, now: Self.base + 100)
        #expect(b.urls == ["https://fine.example/"])
    }

    @Test func historyStateIsCompactAndRoundTrips() throws {
        var state = SyncHistoryState()
        for i in 0..<1000 { state.known[UUID()] = .init(seconds: 1_700_000_000 + Int64(i), digest: i % 2 == 0 ? SyncCrypto.random(16) : nil) }
        state.deletions = [UUID(), UUID()]
        state.remember(.init(after: 0, before: 10, changed: "0000000000001-0000-a"))
        let data = try JSONEncoder().encode(state)
        #expect(data.count < 1000 * 60)
        #expect(try JSONDecoder().decode(SyncHistoryState.self, from: data) == state)
        // A damaged blob is an error, never a partial read.
        #expect(throws: (any Error).self) {
            try JSONDecoder().decode(SyncHistoryState.self, from: Data(#"{"known":"AAAA","deletions":"","clears":[]}"#.utf8))
        }
        // Older state files without history still read.
        let old = try JSONDecoder().decode(SyncSpaceState.self, from: Data(#"{"cursor":3,"clock":{"device":"d"},"records":{}}"#.utf8))
        #expect(old.history == nil && old.cursor == 3)
    }

    // MARK: Tabs

    @Test func eachDeviceHasOneTabsRecordReplacedWhole() throws {
        let server = Server()
        var a = Peer("a", name: "A's Mac"), b = Peer("b", name: "B's Mac")
        a.data.tabs = [SyncTabWindow(tabs: [SyncTab(title: "WebKit", url: "https://webkit.org/", pinned: true, lastUsed: Date()),
                                            SyncTab(title: "Script", url: "javascript:alert(1)")]),
                       SyncTabWindow(tabs: [SyncTab(title: "Swift", url: "https://swift.org/")])]
        b.data.tabs = [SyncTabWindow(tabs: [SyncTab(title: "B", url: "https://b.example/")])]
        a.sync(server, now: Self.base)
        b.sync(server, now: Self.base + 100)
        a.sync(server, now: Self.base + 200)
        let fromA = b.engine.otherDevices()
        #expect(fromA.map(\.name) == ["A's Mac"])
        #expect(fromA.first?.windows.map { $0.map(\.url) } == [["https://webkit.org/"], ["https://swift.org/"]])
        #expect(fromA.first?.windows.first?.first?.pinned == true)
        #expect(a.engine.otherDevices().map(\.name) == ["B's Mac"])
        #expect(server.records.values.filter { $0.collection == SyncEngine.tabs }.count == 2)

        // A's tabs change: the same record, replaced.
        a.data.tabs = [SyncTabWindow(tabs: [SyncTab(title: "Only", url: "https://only.example/")])]
        a.sync(server, now: Self.base + 300)
        b.sync(server, now: Self.base + 400)
        #expect(server.records.values.filter { $0.collection == SyncEngine.tabs }.count == 2)
        #expect(b.engine.otherDevices().first?.windows.flatMap { $0 }.map(\.title) == ["Only"])

        // A is removed from the account on B: its tabs go.
        b.engine.deleteTabs(ofDevice: "a")
        b.sync(server, now: Self.base + 500)
        #expect(b.engine.otherDevices().isEmpty)
        #expect(server.records[SyncSpaceState.key(SyncEngine.tabs, a.engine.tabsID)]?.deleted == true)
        // B's own record can't be deleted that way.
        b.engine.deleteTabs(ofDevice: "b")
        #expect(b.engine.state.records[SyncSpaceState.key(SyncEngine.tabs, b.engine.tabsID)]?.deleted == false)
    }

    @Test func hostileTabsAreRefusedOrCleaned() throws {
        let server = Server()
        var b = Peer("b")
        let probe = SyncEngine(space: SyncMergeTests.space, keys: SyncMergeTests.keys, state: SyncSpaceState(device: "x"))
        var tabs: [JSONValue] = [
            .object(["title": .string("Bad"), "url": .string("javascript:alert(1)")]),
            .object(["title": .string("File"), "url": .string("file:///etc/passwd")]),
            .object(["title": .string("Long"), "url": .string("https://" + String(repeating: "a", count: 9000) + ".example/")]),
            .object(["title": .string("Ti\u{0007}tle\n" + String(repeating: "x", count: 1000)), "url": .string("https://ok.example/"),
                     "pinned": .string("yes")]),
        ]
        for i in 0..<1500 { tabs.append(.object(["title": .string("Tab \(i)"), "url": .string("https://many.example/\(i)")])) }
        server.post([
            try Self.envelope(SyncEngine.tabs, probe.tabsID(for: "evil"),
                              ["deviceName": .string("Evil\u{0000}Mac " + String(repeating: "n", count: 200)), "platform": .string("Mac OS!"),
                               "windows": .array([.object(["tabs": .array(tabs)])])], device: "evil"),
            // Written by one device under another's id.
            try Self.envelope(SyncEngine.tabs, probe.tabsID(for: "someone"), ["deviceName": .string("Impostor"),
                              "windows": .array([.object(["tabs": .array([.object(["url": .string("https://x.example/")])])])])], device: "evil"),
            // Not even a list.
            try Self.envelope(SyncEngine.tabs, probe.tabsID(for: "odd"), ["deviceName": .string("Odd"), "windows": .string("no")], device: "odd"),
        ])
        let result = b.sync(server, now: Self.base)
        #expect(result.skipped == 1)
        let devices = b.engine.otherDevices()
        #expect(devices.count == 1)
        let device = try #require(devices.first)
        #expect(device.name.count <= 64 && !device.name.contains("\u{0000}") && device.name.hasPrefix("EvilMac"))
        #expect(device.platform == "")
        let all = device.windows.flatMap { $0 }
        #expect(all.count == SyncEngine.maxRemoteTabs)
        #expect(all.allSatisfy { BrowsingDataRules.isRecordable(URL(string: $0.url)) })
        let first = try #require(all.first)
        #expect(first.url == "https://ok.example/" && first.title.count <= 256 && !first.title.contains("\u{0007}") && !first.pinned)
    }

    @Test func ownTabsAreKeptWithinTheRecordSize() {
        var a = Peer("a")
        let long = String(repeating: "p", count: 8000)
        a.data.tabs = [SyncTabWindow(tabs: (0..<200).map { SyncTab(title: String(repeating: "T", count: 500), url: "https://big.example/\($0)/\(long)") })]
        a.engine.capture(a.data, now: Self.base)
        let uploads = a.engine.pendingUploads(maxRecordBytes: 262_144)
        let tabs = uploads.first { $0.envelope.collection == SyncEngine.tabs }
        #expect(tabs != nil)
        #expect((tabs?.envelope.ciphertext?.count ?? .max) < 200_000)
    }

    // MARK: Addresses

    static func card(_ given: String, city: String = "Leeds") -> AddressCard {
        AddressCard(givenName: given, familyName: "Ford", email: "\(given.lowercased())@example.com", addressLine1: "1 Main Street", city: city)
    }

    @Test func addressesSyncBothWaysAndStayEncryptedAtRest() throws {
        let server = Server()
        var a = Peer("a"), b = Peer("b")
        a.data.addresses = [Self.card("Jack")]
        b.data.addresses = [Self.card("Sam")]
        a.sync(server, now: Self.base)
        b.sync(server, now: Self.base + 100)
        a.sync(server, now: Self.base + 200)
        #expect(Set(a.data.addresses?.map(\.givenName) ?? []) == ["Jack", "Sam"])
        #expect((b.data.addresses ?? []).sorted { $0.givenName < $1.givenName } == (a.data.addresses ?? []).sorted { $0.givenName < $1.givenName })

        // An edit and a deletion travel.
        let index = try #require(b.data.addresses?.firstIndex { $0.givenName == "Jack" })
        b.data.addresses?[index].city = "York"
        b.data.addresses?.removeAll { $0.givenName == "Sam" }
        b.sync(server, now: Self.base + 300)
        a.sync(server, now: Self.base + 400)
        #expect(a.data.addresses?.map(\.givenName) == ["Jack"])
        #expect(a.data.addresses?.first?.city == "York")

        // The state file holds no address in the clear, and opens again with the keys.
        let disk = a.engine.diskState()
        let text = String(decoding: try JSONEncoder().encode(disk), as: UTF8.self)
        #expect(!text.contains("Main Street") && !text.contains("York") && !text.contains("jack@example.com"))
        var reopened = SyncEngine(space: SyncMergeTests.space, keys: SyncMergeTests.keys,
                                  state: try JSONDecoder().decode(SyncSpaceState.self, from: try JSONEncoder().encode(disk)))
        reopened.openDiskState()
        #expect(reopened.state.records == a.engine.state.records)
        // Digests of addresses are keyed: the same card under another key gives another digest.
        let other = SyncEngine(space: SyncMergeTests.space, keys: SyncSpaceKeys(dataKey: SyncCrypto.random(32), idKey: SyncCrypto.random(32)),
                               state: SyncSpaceState(device: "z"))
        let content = SyncEngine.addressContent(Self.card("Jack"))
        #expect(other.digest(SyncEngine.addresses, content) != a.engine.digest(SyncEngine.addresses, content))
    }

    @Test func addressesAreLeftAloneWhileTheBookCantBeRead() {
        let server = Server()
        var a = Peer("a"), b = Peer("b")
        a.data.addresses = [Self.card("Jack")]
        a.sync(server, now: Self.base)
        b.data.addresses = nil
        b.sync(server, now: Self.base + 100)
        #expect(b.data.addresses == nil)
        b.sync(server, now: Self.base + 200)
        // Nothing was deleted for being absent.
        #expect(server.records.values.filter { $0.collection == SyncEngine.addresses && $0.deleted }.isEmpty)
        a.sync(server, now: Self.base + 300)
        #expect(a.data.addresses?.count == 1)
    }

    @Test func hostileAddressesAreRefused() throws {
        let server = Server()
        var b = Peer("b")
        b.data.addresses = []
        server.post([
            try Self.envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .string("Bad\u{0007}")]),
            try Self.envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .string(String(repeating: "a", count: 1025))]),
            try Self.envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .int(3)]),
            try Self.envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .string("")]),
            try Self.envelope(SyncEngine.addresses, "not-a-uuid", ["givenName": .string("Id")]),
            try Self.envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .string("Good"), "unknown": .string("kept")]),
        ])
        b.sync(server, now: Self.base)
        #expect(b.data.addresses?.map(\.givenName) == ["Good"])
        // Refused ones are kept but never deleted for being absent here.
        #expect(server.records.values.filter { $0.collection == SyncEngine.addresses && $0.deleted }.isEmpty)
    }

    // MARK: Extensions

    static let onePassword = SyncExtension(kind: .firefox, id: "{d634138d-c276-4fc8-924b-40a0ea21d284}", name: "1Password", enabled: true)
    static let safari = SyncExtension(kind: .safari, id: "com.example.Blocker.Extension", name: "Blocker", enabled: true,
                                      appStore: "https://apps.apple.com/gb/app/blocker/id1234567890")

    @Test func extensionsAreSuggestedNeverInstalled() throws {
        let server = Server()
        var a = Peer("a"), b = Peer("b"), c = Peer("c")
        a.data.extensions = [Self.onePassword, Self.safari]
        b.data.extensions = []
        c.data.extensions = [Self.safari]
        a.sync(server, now: Self.base)
        b.sync(server, now: Self.base + 100)
        c.sync(server, now: Self.base + 150)
        let suggestions = b.engine.extensionSuggestions(installed: b.data.extensions)
        #expect(suggestions.map(\.name) == ["1Password", "Blocker"])
        #expect(suggestions.last?.appStore?.absoluteString == "https://apps.apple.com/gb/app/blocker/id1234567890")
        #expect(b.data.extensions == [])
        // C has the Safari one: only 1Password is suggested there.
        #expect(c.engine.extensionSuggestions(installed: c.data.extensions).map(\.name) == ["1Password"])

        // B installs 1Password itself: no longer suggested.
        b.data.extensions = [Self.onePassword]
        b.sync(server, now: Self.base + 200)
        #expect(b.engine.extensionSuggestions(installed: b.data.extensions).map(\.name) == ["Blocker"])

        // A removes Blocker: the suggestion goes from B; C keeps Blocker and doesn't send it back.
        a.data.extensions = [Self.onePassword]
        a.sync(server, now: Self.base + 300)
        b.sync(server, now: Self.base + 400)
        c.sync(server, now: Self.base + 500)
        c.sync(server, now: Self.base + 600)
        #expect(b.engine.extensionSuggestions(installed: b.data.extensions).isEmpty)
        #expect(c.data.extensions == [Self.safari])
        #expect(server.records[SyncSpaceState.key(SyncEngine.extensions, a.engine.extensionID(Self.safari))]?.deleted == true)
        // If C removes it and adds it again later, it is listed again.
        c.data.extensions = []
        c.sync(server, now: Self.base + 700)
        c.data.extensions = [Self.safari]
        c.sync(server, now: Self.base + 800)
        #expect(server.records[SyncSpaceState.key(SyncEngine.extensions, a.engine.extensionID(Self.safari))]?.deleted == false)

        // Dismissed here: not suggested again here.
        b.sync(server, now: Self.base + 900)
        let blocker = b.engine.extensionSuggestions(installed: b.data.extensions)
        #expect(blocker.map(\.name) == ["Blocker"])
        b.engine.dismissSuggestion(try #require(blocker.first).id)
        #expect(b.engine.extensionSuggestions(installed: b.data.extensions).isEmpty)
        // Unknown before the list is loaded: nothing suggested, nothing deleted.
        #expect(b.engine.extensionSuggestions(installed: nil).isEmpty)
    }

    @Test func hostileExtensionsAreRefused() throws {
        let server = Server()
        var b = Peer("b")
        b.data.extensions = []
        let probe = SyncEngine(space: SyncMergeTests.space, keys: SyncMergeTests.keys, state: SyncSpaceState(device: "x"))
        func id(_ kind: SyncExtension.Kind, _ name: String) -> String {
            probe.extensionID(SyncExtension(kind: kind, id: name, name: "", enabled: true))
        }
        server.post([
            try Self.envelope(SyncEngine.extensions, id(.firefox, "<script>"), ["kind": .string("firefox"), "id": .string("<script>"), "name": .string("Bad id")]),
            try Self.envelope(SyncEngine.extensions, "windowsonly", ["kind": .string("windows"), "id": .string("x@y"), "name": .string("Windows")]),
            // The id doesn't match the record's natural key.
            try Self.envelope(SyncEngine.extensions, id(.firefox, "real@example.com"), ["kind": .string("firefox"), "id": .string("other@example.com"), "name": .string("Swapped")]),
            try Self.envelope(SyncEngine.extensions, id(.safari, "com.evil.App"), ["kind": .string("safari"), "id": .string("com.evil.App"),
                                                                                  "name": .string("Evil\u{0000}"), "appStore": .string("https://evil.example/app/id1")]),
            try Self.envelope(SyncEngine.extensions, id(.firefox, "fine@example.com"), ["kind": .string("firefox"), "id": .string("fine@example.com"),
                                                                                       "name": .string(String(repeating: "n", count: 201))]),
        ])
        b.sync(server, now: Self.base)
        let suggestions = b.engine.extensionSuggestions(installed: b.data.extensions)
        #expect(suggestions.map(\.extensionID) == ["com.evil.App"])
        #expect(suggestions.first?.name == "Evil" && suggestions.first?.appStore == nil)
    }

    @Test func extensionIdentifiersAndStoreLinksAreChecked() {
        #expect(SyncEngine.validFirefoxID("{d634138d-c276-4fc8-924b-40a0ea21d284}"))
        #expect(SyncEngine.validFirefoxID("uBlock0@raymondhill.net"))
        #expect(!SyncEngine.validFirefoxID("{not-a-uuid}"))
        #expect(!SyncEngine.validFirefoxID("no-at-sign"))
        #expect(!SyncEngine.validFirefoxID("a@b/../c"))
        #expect(!SyncEngine.validFirefoxID("a@"))
        #expect(SyncEngine.validBundleID("com.agilebits.onepassword7.1PasswordSafariAppExtension"))
        #expect(!SyncEngine.validBundleID("nodots"))
        #expect(!SyncEngine.validBundleID("com..empty"))
        #expect(!SyncEngine.validBundleID("com.ex ample"))
        for good in ["https://apps.apple.com/app/id1569813296", "https://apps.apple.com/gb/app/1password-for-safari/id1569813296",
                     "https://apps.apple.com/us/app/id1"] {
            #expect(SyncEngine.appStoreURL(good) != nil, "\(good)")
        }
        for bad in ["http://apps.apple.com/app/id1", "https://apps.apple.com.evil.example/app/id1", "https://evil.example/app/id1",
                    "https://apps.apple.com/app/id1?x=1", "https://apps.apple.com/app/id1#f", "https://u@apps.apple.com/app/id1",
                    "https://apps.apple.com:8443/app/id1", "https://apps.apple.com/app/idabc", "https://apps.apple.com/story/id1",
                    "javascript:alert(1)", "macappstore://apps.apple.com/app/id1", "https://apps.apple.com/../app/id1"] {
            #expect(SyncEngine.appStoreURL(bad) == nil, "\(bad)")
        }
    }

    // MARK: Review fixes

    @Test func addressesKeepJoinersAndUnsendableCardsAreHeldNotDeleted() throws {
        let server = Server()
        var a = Peer("a"), b = Peer("b")
        // A Persian name with a zero-width non-joiner, and an emoji with joiners.
        let persian = AddressCard(givenName: "مهر\u{200C}نوش", familyName: "👩\u{200D}💻", city: "Tehran")
        var card = Self.card("Jack")
        a.data.addresses = [persian, card]
        b.data.addresses = []
        a.sync(server, now: Self.base)
        b.sync(server, now: Self.base + 100)
        #expect(b.data.addresses?.first { $0.id == persian.id } == persian)

        // A field this device can't send (too long, or a control character): held here, not deleted anywhere.
        card.addressLine2 = String(repeating: "x", count: 2000)
        a.data.addresses = [persian, card]
        a.sync(server, now: Self.base + 200)
        let key = SyncSpaceState.key(SyncEngine.addresses, card.id.uuidString.lowercased())
        #expect(server.records[key]?.deleted == false)
        #expect(a.engine.state.records[key]?.dirty == false)
        a.data.addresses = [persian, AddressCard(id: card.id, givenName: "Jack\u{0007}")]
        a.sync(server, now: Self.base + 300)
        #expect(server.records[key]?.deleted == false)
        b.sync(server, now: Self.base + 400)
        #expect(b.data.addresses?.contains { $0.id == card.id } == true)
        // Deleting it for real still deletes it.
        a.data.addresses = [persian]
        a.sync(server, now: Self.base + 500)
        #expect(server.records[key]?.deleted == true)

        // Bidirectional overrides and separators are refused in received addresses.
        server.post([try Self.envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .string("evil\u{202E}txt.exe")]),
                     try Self.envelope(SyncEngine.addresses, UUID().uuidString.lowercased(), ["givenName": .string("two\u{2028}lines")])])
        b.sync(server, now: Self.base + 600)
        #expect(b.data.addresses?.map(\.id) == [persian.id])
    }

    @Test func receivedTextLosesUnsafeCharactersButKeepsJoiners() {
        #expect(SyncEngine.cleanText("abc\u{202E}gpj.exe", max: 64) == "abcgpj.exe")
        #expect(SyncEngine.cleanText("a\u{2066}b\u{2069}c\u{200F}d\u{061C}e", max: 64) == "abcde")
        #expect(SyncEngine.cleanText("one\u{2028}two\u{2029}three\nfour\u{0000}", max: 64) == "onetwothreefour")
        #expect(SyncEngine.cleanText("می\u{200C}خواهم 👩\u{200D}💻", max: 64) == "می\u{200C}خواهم 👩\u{200D}💻")
        #expect(SyncEngine.hasControlCharacters("x\u{202D}y") && !SyncEngine.hasControlCharacters("x\u{200D}y"))
    }

    /// A full read (purged deletions, a restored server, or one that leaves records out): nothing local is dropped,
    /// and everything the server lacks is sent again (spec 7.7).
    @Test func aFullReadKeepsEverythingAndSendsItAgain() {
        let server = Server()
        var a = Peer("a")
        let visit = a.visit("https://kept.example/", minutesAgo: 30)
        a.data.favourites = [BookmarkRecord(title: "Fav", url: "https://fav.example/", folder: "")]
        a.data.addresses = [AddressCard(givenName: "Ada", city: "London")]
        a.data.tabs = [SyncTabWindow(tabs: [SyncTab(title: "Mine", url: "https://mine.example/")])]
        a.sync(server, now: Self.base)
        #expect(a.engine.historyState.known[visit.id] != nil)
        let before = a.data

        a.engine.reconcile(seen: [])
        a.engine.capture(a.data, now: Self.base + 100)
        #expect(a.data == before)
        let sent = Set(a.engine.pendingUploads(maxRecordBytes: 262_144).map(\.envelope.collection))
        #expect(sent.isSuperset(of: [SyncEngine.favourites, SyncEngine.addresses, SyncEngine.tabs, SyncEngine.settings, SyncEngine.profile]))
        #expect(a.engine.pendingVisits(a.data.history, cutoff: nil).map(\.id) == [visit.id])
    }

    @Test func historyIsPrunedFromSyncOnlyWithARetentionTheSpaceHas() throws {
        let server = Server()
        var b = Peer("b")
        b.data.settings.historyRetentionDays = 30
        // The space's value is out of range: B keeps its own, and prunes nothing from sync with it.
        server.post([try Self.envelope(SyncEngine.settings, b.engine.settingID("privacy.historyRetentionDays"), ["value": .int(99_999)])])
        let old = try Self.envelope(SyncEngine.history, UUID().uuidString.lowercased(),
                                    ["url": .string("https://old.example/"), "visited": .string(SyncEngine.isoDate(Date().addingTimeInterval(-100 * 86_400)))])
        server.post([old])
        b.sync(server, now: Self.base)
        #expect(b.data.settings.historyRetentionDays == 30)
        #expect(b.engine.spaceRetentionCutoff() == nil)
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, old.id)]?.deleted == false)
        // Once B sets a value itself, the space has it, and the old visit goes.
        b.data.settings.historyRetentionDays = 60
        b.sync(server, now: Self.base + 100)
        #expect(b.engine.spaceRetentionCutoff() != nil)
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, old.id)]?.deleted == true)
    }

    @Test func anUnreadableExtensionListDeletesNothing() {
        let server = Server()
        var a = Peer("a")
        a.data.extensions = [Self.onePassword]
        a.sync(server, now: Self.base)
        a.data.extensions = nil
        a.sync(server, now: Self.base + 100)
        #expect(server.records.values.filter { $0.collection == SyncEngine.extensions && $0.deleted }.isEmpty)
    }
}
