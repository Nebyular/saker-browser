import CryptoKit
import Foundation
import Testing
@testable import Saker

/// What version 2 of Saker Sync changes (saker-sync-server: docs/sync/saker-sync-v2.md), with the spec's vectors.
struct SyncVersion2Tests {
    static func vectors() throws -> JSONValue { try JSONValue.decode(Data(vectorsJSON2.utf8)) }

    private func hex(_ text: String) -> Data {
        let digits = Array(text.utf8)
        return Data(stride(from: 0, to: digits.count, by: 2).compactMap { UInt8(String(decoding: digits[$0..<$0 + 2], as: UTF8.self), radix: 16) })
    }
    private func b64(_ text: String) throws -> Data { try #require(Data(base64Encoded: text)) }

    // MARK: Vectors

    @Test(arguments: 0..<4) func keyVectors(_ index: Int) throws {
        let vector = try Self.vectors().list("keys")[index]
        let keys = try SyncCrypto.deriveKeys2(username: vector.text("username"), passphrase: vector.text("passphrase"), salt: b64(vector.text("kdfSaltBase64")),
                                              memoryKiB: Int(vector.number("memoryKiB")), iterations: Int(vector.number("iterations")))
        #expect(keys.masterKey == (try hex(vector.text("masterKeyHex"))))
        #expect(keys.signingKey.rawRepresentation == (try hex(vector.text("signingKeyHex"))))
        #expect(keys.publicKey == (try b64(vector.text("publicKeyBase64"))))
    }

    @Test func hostVectors() throws {
        for vector in try Self.vectors().list("hosts") {
            let address = SyncServerAddress(url: try #require(URL(string: vector.text("address"))), pin: nil)
            #expect(try address.proofHost == vector.text("host"))
        }
    }

    @Test func proofVectors() throws {
        for vector in try Self.vectors().list("proofs") {
            let message = SyncCrypto.proofMessage(purpose: try vector.text("purpose"), username: try vector.text("username"), host: try vector.text("host"),
                                                  spki: hex(try vector.text("spkiSha256Hex")), challenge: try b64(vector.text("challengeBase64")),
                                                  detail: try b64(vector.text("detailBase64")))
            #expect(message == (try hex(vector.text("messageHex"))))
            let key = try P256.Signing.PublicKey(x963Representation: b64(vector.text("publicKeyBase64")))
            #expect(key.isValidSignature(try .init(rawRepresentation: b64(vector.text("signatureBase64"))), for: message))
        }
    }

    @Test func bundleAndRecordVectors() throws {
        for vector in try Self.vectors().list("bundles") {
            let sealed = SyncCrypto.Sealed(nonce: try b64(vector.text("nonceBase64")), ciphertext: try b64(vector.text("ciphertextBase64")))
            let key = hex(try vector.text("masterKeyHex"))
            let plaintext = Data(try vector.text("plaintext").utf8)
            #expect(try SyncCrypto.open(sealed, key: key, aad: SyncCrypto.bundleAAD2) == plaintext)
            let bundle = try SyncBundle(plaintext: plaintext)
            #expect(bundle.version == 2 && !bundle.spaces.isEmpty)
            // Never taken for one of version 1, or the other way round.
            let wrapped = SyncAPI.Bundle(nonce: sealed.nonce, ciphertext: sealed.ciphertext, revision: bundle.revision)
            #expect(try SyncBundle.open(wrapped, masterKey: key, version: 2) == bundle)
            #expect(throws: (any Error).self) { try SyncBundle.open(wrapped, masterKey: key, version: 1) }
        }
        for vector in try Self.vectors().list("records") {
            let aad = SyncCrypto.recordAAD(space: try vector.text("space"), collection: try vector.text("collection"), id: try vector.text("id"))
            #expect(aad == Data(try vector.text("aad").utf8))
            let sealed = SyncCrypto.Sealed(nonce: try b64(vector.text("nonceBase64")), ciphertext: try b64(vector.text("ciphertextBase64")))
            #expect(try SyncCrypto.open(sealed, key: b64(vector.text("dataKeyBase64")), aad: aad) == Data(vector.text("plaintext").utf8))
        }
        for vector in try Self.vectors().list("recordIds") {
            #expect(try SyncCrypto.recordID(idKey: b64(vector.text("idKeyBase64")), collection: vector.text("collection"),
                                            naturalKey: vector.text("naturalKey")) == vector.text("recordId"))
        }
    }

    @Test func addOnsInstallByThemselvesOnlyWithinWhatWasApproved() throws {
        for vector in try Self.vectors().list("extensionPermissions") {
            let approved = try vector.list("approved").compactMap(\.string), asked = try vector.list("asked").compactMap(\.string)
            #expect(Set(asked).isSubset(of: approved) == vector["automatic"]?.bool)
        }
        // As published: what Saker adds to a manifest doesn't count, and optional permissions aren't required.
        let manifest: [String: Any] = ["permissions": ["storage", "nativeMessaging"], "host_permissions": ["https://a.example/*"],
                                       "optional_permissions": ["tabs"], "omnibox": ["keyword": "Go"],
                                       "content_scripts": [["matches": ["*://b.example/*"], "js": ["x.js"]]],
                                       ExtensionPackage.sakerKey: ["permissions": ["storage"]]]
        #expect(ExtensionPackage.required(manifest) == ["storage", "https://a.example/*", "*://b.example/*", "omnibox:Go"])
    }

    // MARK: Pinned tabs and groups

    typealias Device = SyncMergeTests.Device
    private static func data(_ groups: [SharedTabsData.Group] = [], _ tabs: [SharedTabsData.Tab]) -> SyncLocalData {
        var data = Device.empty()
        data.shared = SharedTabsData(groups: groups, tabs: tabs)
        return data
    }
    private static func pin(_ url: String, colour: String? = nil) -> SharedTabsData.Tab {
        .init(id: UUID(), title: url, url: url, pinned: true, colour: colour)
    }
    /// SyncSession's order: read, match with the space's, then send.
    private static func sync(_ device: inout Device, _ server: SyncMergeTests.Server) {
        if device.merged { device.engine.capture(device.data) }
        device.data.keptTabs = []
        let result = device.engine.apply(server.since(device.engine.state.cursor), to: &device.data)
        device.engine.settle(result.accepted, applied: device.data, actual: device.data)
        device.engine.state.sharedMerged = true
        device.engine.capture(device.data)
        device.merged = true
        let uploads = device.engine.pendingUploads(maxRecordBytes: 262_144)
        server.post(uploads.map(\.envelope))
        device.engine.markUploaded(uploads)
    }

    @Test func pinnedTabsAndGroupsAreTheSameOnBothDevices() throws {
        let server = SyncMergeTests.Server()
        let group = SharedTabsData.Group(id: UUID(), name: "Holiday", colour: "#1a73e8")
        let one = Self.pin("https://one.example/"), two = Self.pin("https://two.example/", colour: "#d93025")
        let grouped = SharedTabsData.Tab(id: UUID(), title: "Trip", url: "https://trip.example/", pinned: false, group: group.id)
        var a = Device("a", data: Self.data([group], [one, two, grouped]))
        // The other device already has one of them pinned, and one of its own.
        let own = Self.pin("https://own.example/")
        var b = Device("b", data: Self.data([], [Self.pin("https://one.example/"), own]))
        Self.sync(&a, server); Self.sync(&b, server); Self.sync(&a, server)
        #expect(a.data.shared == b.data.shared)
        #expect(a.data.shared?.tabs.map(\.url) == ["https://one.example/", "https://two.example/", "https://own.example/", "https://trip.example/"])
        #expect(b.data.shared?.tabs.first?.id == one.id && b.data.shared?.groups == [group])

        // Order, colour and name; then nothing more goes either way.
        b.data.shared?.tabs.swapAt(0, 2)
        b.data.shared?.tabs[1].colour = nil
        b.data.shared?.groups[0].name = "Italy"
        Self.sync(&b, server); Self.sync(&a, server)
        #expect(a.data.shared == b.data.shared && a.data.shared?.groups.first?.name == "Italy")
        #expect(a.data.shared?.tabs.map(\.url).first == "https://own.example/" && a.data.shared?.tabs[1].colour == nil)
        let cursor = server.cursor
        Self.sync(&b, server); Self.sync(&a, server)
        #expect(server.cursor == cursor)

        // Closed there: closed here. Unpinned there: kept here as an ordinary tab.
        b.data.shared?.tabs.removeAll { $0.id == own.id }
        Self.sync(&b, server); Self.sync(&a, server)
        #expect(a.data.closedTabs == [own.id])
        b.data.shared?.tabs.removeAll { $0.id == two.id }
        b.data.keptTabs = [two.id]
        Self.sync(&b, server); Self.sync(&a, server)
        #expect(a.data.closedTabs.isEmpty && a.data.shared?.tabs.contains { $0.id == two.id } == false)

        // The group's last tab goes, and its group with it.
        b.data.shared = SharedTabsData(groups: [], tabs: b.data.shared!.tabs.filter(\.pinned))
        Self.sync(&b, server); Self.sync(&a, server)
        #expect(a.data.shared?.groups.isEmpty == true && a.data.closedTabs == [grouped.id])
    }

    @Test func aTabWhoseGroupIsMissingIsKeptAndNotShown() throws {
        let server = SyncMergeTests.Server()
        let group = SharedTabsData.Group(id: UUID(), name: "G", colour: "#1a73e8")
        let tab = SharedTabsData.Tab(id: UUID(), title: "T", url: "https://t.example/", pinned: false, group: group.id)
        var a = Device("a", data: Self.data([group], [tab]))
        Self.sync(&a, server)
        let key = SyncSpaceState.key(SyncEngine.tabGroups, group.id.uuidString.lowercased())
        let late = server.records.removeValue(forKey: key)
        var b = Device("b", data: Self.data([], []))
        Self.sync(&b, server); Self.sync(&b, server)
        #expect(b.data.shared == SharedTabsData())
        #expect(server.records.values.allSatisfy { !$0.deleted })
        server.post([try #require(late)])
        Self.sync(&b, server)
        // Reading from the start again shows both.
        b.engine.state.cursor = 0
        Self.sync(&b, server)
        #expect(b.data.shared == a.data.shared)
    }

    /// One device closes a group's only tab while another adds one to it.
    @Test func aTabOfADeletedGroupBecomesAnOrdinaryOne() throws {
        let server = SyncMergeTests.Server()
        let group = SharedTabsData.Group(id: UUID(), name: "G", colour: "#1a73e8")
        func tab(_ name: String) -> SharedTabsData.Tab { .init(id: UUID(), title: name, url: "https://\(name).example/", pinned: false, group: group.id) }
        let first = tab("first"), second = tab("second")
        var a = Device("a", data: Self.data([group], [first])), b = Device("b", data: Self.data([], []))
        Self.sync(&a, server); Self.sync(&b, server)
        b.data.shared?.tabs.append(second)
        b.engine.capture(b.data)
        a.data.shared = SharedTabsData()
        Self.sync(&a, server); Self.sync(&b, server)
        // Not closed on the device that has it, and gone from the space.
        #expect(b.data.shared == SharedTabsData() && !b.data.closedTabs.contains(second.id))
        let record = try #require(server.records[SyncSpaceState.key(SyncEngine.sharedTabs, second.id.uuidString.lowercased())])
        #expect(record.deleted)
        Self.sync(&a, server)
        #expect(a.data.shared == SharedTabsData() && !a.data.closedTabs.contains(second.id))
    }

    /// Removed on one device and kept on another: an update there doesn't bring it back, turning it off or on does.
    @Test func anExtensionKeptHereIsntSentBackByAnUpdate() throws {
        let server = SyncMergeTests.Server()
        var item = SyncExtension(kind: .firefox, id: "a@b.example", name: "Blocker", enabled: true, permissions: ["storage"])
        var a = Device("a", data: Device.empty()), b = Device("b", data: Device.empty())
        a.data.extensions = [item]; b.data.extensions = [item]
        Self.sync(&a, server); Self.sync(&b, server); Self.sync(&a, server)
        a.data.extensions = []
        Self.sync(&a, server); Self.sync(&b, server)
        let key = SyncSpaceState.key(SyncEngine.extensions, a.engine.extensionID(item))
        #expect(server.records[key]?.deleted == true)
        item.name = "Blocker 2"; item.permissions = ["storage", "tabs"]
        b.data.extensions = [item]
        Self.sync(&b, server)
        #expect(server.records[key]?.deleted == true)
        item.enabled = false
        b.data.extensions = [item]
        Self.sync(&b, server)
        #expect(server.records[key]?.deleted == false)
    }

    @Test func permissionListsHaveLimits() {
        #expect(SyncEngine.validPermissions(Array(repeating: String(repeating: "a", count: 1024), count: 64)))
        #expect(!SyncEngine.validPermissions(Array(repeating: String(repeating: "a", count: 1024), count: 65)))
        let manifest: [String: Any] = ["devtools_page": "d.html", "chrome_url_overrides": ["newtab": "n.html"], "chrome_settings_overrides": ["homepage": "x"],
                                       "browser_specific_settings": ["gecko": ["data_collection_permissions": ["required": ["none", "locationInfo"], "optional": ["healthInfo"]]]]]
        #expect(ExtensionPackage.required(manifest) == ["devtools_page", "chrome_url_overrides", "chrome_settings_overrides", "data:locationInfo"])
    }

    @Test func eachWindowOrdersOnlyItsOwnTabs() {
        struct Item: Identifiable, Equatable { let id: String }
        func merge(_ old: String, _ windows: [String]) -> String {
            SharedTabs.merge(old.map { Item(id: String($0)) }, with: windows.map { $0.map { Item(id: String($0)) } }).map(\.id).joined()
        }
        #expect(merge("abcd", ["ac", "bd"]) == "abcd")
        #expect(merge("abcd", ["bd", "ac"]) == "abcd")
        #expect(merge("abcd", ["ca", "bd"]) == "cbad")
        #expect(merge("abcd", ["axc"]) == "axbcd")
        #expect(merge("abcd", ["xa"]) == "xabcd")
        #expect(merge("", ["ab", "c"]) == "abc")
    }

    // MARK: Received records

    @Test func aRecordMustNameTheKeyItsIDComesFrom() throws {
        let server = SyncMergeTests.Server()
        var a = Device("a")
        a.sync(server)
        let keys = SyncMergeTests.keys, id = try #require(a.engine.readingListID("https://read.example/"))
        func post(_ fields: [String: JSONValue], id: String, deleted: Bool = false) throws {
            var payload = fields
            payload["v"] = .int(2)
            payload["changed"] = .string(SyncMergeTests.stamp(SyncMergeTests.soon, "x"))
            let sealed = try keys.seal(JSONValue.object(payload).canonicalData, aad: SyncCrypto.recordAAD(space: SyncMergeTests.space, collection: SyncEngine.readingList, id: id))
            server.post([.init(space: SyncMergeTests.space, collection: SyncEngine.readingList, id: id, nonce: sealed.nonce, ciphertext: sealed.ciphertext, deleted: deleted)])
        }
        let page: [String: JSONValue] = ["url": .string("https://read.example/"), "title": .string("Read"), "added": .string("2026-12-14T00:00:00Z"), "read": .bool(false)]
        try post(page, id: id)
        #expect(a.sync(server).skipped == 1 && a.data.readingList.isEmpty)
        try post(page.merging(["key": .string("https://other.example/")]) { $1 }, id: id)
        #expect(a.sync(server).skipped == 1)
        // The right key for the id, but a page with another address.
        try post(page.merging(["key": .string("https://read.example/"), "url": .string("https://other.example/")]) { $1 }, id: id)
        #expect(a.sync(server).skipped == 1 && a.data.readingList.isEmpty)
        try post(page.merging(["key": .string("https://read.example/")]) { $1 }, id: id)
        #expect(a.sync(server).skipped == 0 && a.data.readingList.map(\.title) == ["Read"])
        // An emptied id isn't a deletion.
        let clock = a.engine.state.clock
        try post(["deleted": .bool(true), "void": .bool(true)], id: id, deleted: true)
        a.sync(server)
        #expect(a.data.readingList.count == 1 && a.engine.state.clock == clock)
    }
}

/// Moving a version 1 account to version 2, against SyncSessionTests' made-up server.
extension SyncSessionTests {
    /// Puts a session back as Saker 0.1.2 left it: a version 1 link, bundle, keys and records.
    private func asVersion1(_ fixture: Fixture, _ profile: MemoryProfile, passphrase: String) throws -> SyncSession {
        let salt = Data((0..<16).map { UInt8($0) })
        let keys = try SyncCrypto.deriveKeys(passphrase: passphrase, salt: salt, memoryKiB: 65536, iterations: 3)
        let space = "8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b", device = "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
        let dataKey = SyncCrypto.random(32), idKey = SyncCrypto.random(32)
        let entry = JSONValue.object(["dataKey": .string(dataKey.base64EncodedString()), "idKey": .string(idKey.base64EncodedString())])
        var bundle = try SyncBundle(plaintext: JSONValue.object(["v": .int(1), "revision": .int(1), "spaces": .object([space: entry])]).canonicalData)
        let sealed = try bundle.seal(masterKey: keys.masterKey, revision: 1)
        var engine = SyncEngine(space: space, keys: SyncSpaceKeys(dataKey: dataKey, idKey: idKey, version: 1), state: SyncSpaceState(device: device), deviceName: "Test Mac")
        engine.capture(profile.data)
        let uploads = engine.pendingUploads(maxRecordBytes: 262_144)
        engine.markUploaded(uploads)
        engine.state.merged = true
        engine.state.joined = 1
        engine.state.lastSync = Date()
        fixture.server.lock.withLock {
            fixture.server.kdf = ["salt": salt.base64EncodedString(), "memory": 65536, "iterations": 3]
            fixture.server.bundle = ["nonce": sealed.nonce.base64EncodedString(), "ciphertext": sealed.ciphertext.base64EncodedString(), "revision": 1]
            for upload in uploads {
                fixture.server.cursor += 1
                fixture.server.records.append(["space": space, "collection": upload.envelope.collection, "id": upload.envelope.id, "deleted": upload.envelope.deleted,
                                               "nonce": upload.envelope.nonce!.base64EncodedString(), "ciphertext": upload.envelope.ciphertext!.base64EncodedString(),
                                               "cursor": fixture.server.cursor, "device": device])
            }
        }
        engine.state.cursor = fixture.server.cursor
        struct Saved: Encodable { var link: SyncLink; var state: SyncSpaceState }
        var link = SyncLink(server: fixture.address, username: "tester", deviceID: device, deviceName: "Test Mac", bundleRevision: 1, space: space, salt: salt)
        link.version = nil
        let file = fixture.folder.appendingPathComponent("sync.json")
        try SyncSession.encoder.encode(Saved(link: link, state: engine.state)).write(to: file)
        try fixture.secrets.save(SyncSecrets(token: "token", masterKey: keys.masterKey, bundle: bundle.plaintext), "test")
        let session = SyncSession(file: file, secretStore: fixture.secrets, secretAccount: "test", local: profile)
        try session.loadSecrets()
        return session
    }

    @Test func aVersion1AccountMovesToVersion2() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let passphrase = "a passphrase for the session tests"
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: "")]
        profile.data.readingList = [ReadingListRecord(title: "Read", url: "https://read.example/")]
        let session = try asVersion1(fixture, profile, passphrase: passphrase)
        #expect(session.link?.accountVersion == 1)
        try await session.sync()
        #expect(fixture.server.lock.withLock { fixture.server.paths }.allSatisfy { $0.hasPrefix("/v1/") })
        // Someone with the server's data and version 1's key planted a favourite this device never saw.
        let before = try keys(session)
        let engine = try #require(session.engine)
        let planted = JSONValue.object(["v": .int(1), "changed": .string("1765595700000-0000-x"), "type": .string("page"), "title": .string("Planted"),
                                        "url": .string("https://planted.example/"), "folder": .string(""), "position": .string("V")])
        let plantedID = "11111111-2222-4333-8444-555555555555"
        let box = try SyncCrypto.seal(planted.canonicalData, key: before.dataKey, aad: SyncCrypto.recordAAD(space: engine.space, collection: SyncEngine.favourites, id: plantedID))

        // A wrong passphrase sends nothing but the question for the parameters.
        fixture.server.lock.withLock { fixture.server.paths = [] }
        await #expect(throws: SyncError.passphraseMismatch) { try await session.upgradeAccount(passphrase: "not the passphrase at all") }
        #expect(!fixture.server.lock.withLock { fixture.server.paths }.contains("/v2/account/upgrade"))
        // It arrives after this device's last sync, while the account moves.
        fixture.server.onUpgrade = { server in
            server.cursor += 1
            server.records.append(["space": engine.space, "collection": SyncEngine.favourites, "id": plantedID, "deleted": false,
                                   "nonce": box.nonce.base64EncodedString(), "ciphertext": box.ciphertext.base64EncodedString(), "cursor": server.cursor, "device": "x"])
        }
        try await session.upgradeAccount(passphrase: passphrase)
        #expect(session.link?.accountVersion == 2)
        let after = try keys(session)
        #expect(after.version == 2 && after.dataKeyNext == nil && after.dataKey != before.dataKey && after.idKey != before.idKey)
        let records = fixture.server.lock.withLock { fixture.server.records }
        #expect(records.allSatisfy { opens($0, with: after.dataKey) })
        #expect(profile.data.favourites.map(\.title) == ["WebKit"] && profile.data.readingList.map(\.title) == ["Read"])
        // From here on only version 2 is spoken, and there is nothing left to send.
        fixture.server.lock.withLock { fixture.server.paths = [] }
        let report = try await session.sync()
        #expect(report.sent == 0 && report.skipped == 0)
        #expect(fixture.server.lock.withLock { fixture.server.paths }.allSatisfy { $0.hasPrefix("/v2/") || $0 == "/v1/info" })

        // A new device signs in and gets everything, without what was planted.
        let other = MemoryProfile()
        let second = SyncSession(file: fixture.folder.appendingPathComponent("second.json"), secretStore: MemorySyncSecretStore(), secretAccount: "second", local: other)
        try await second.signIn(server: fixture.address, username: "tester", passphrase: passphrase, deviceName: "PC")
        try second.linkExistingSpace(engine.space)
        try await second.commitFirstSync(try await second.prepareFirstSync())
        #expect(other.data.favourites.map(\.title) == ["WebKit"] && other.data.readingList.map(\.title) == ["Read"])
    }

    /// Version 1's own rotation, interrupted before the move: its key opens records, and the space stays readable.
    @Test func anUnfinishedVersion1RotationSurvivesTheMove() throws {
        let keys = (0..<3).map { _ in SyncCrypto.random(32) }
        let entry = JSONValue.object(["dataKey": .string(keys[0].base64EncodedString()), "idKey": .string(keys[1].base64EncodedString()),
                                      "dataKeyNext": .string(keys[2].base64EncodedString())])
        var bundle = try SyncBundle(plaintext: JSONValue.object(["v": .int(1), "revision": .int(1), "spaces": .object(["s": entry])]).canonicalData)
        bundle.moveToVersion2()
        #expect(bundle.spaces["s"]?.dataKeyNext == nil && bundle.spaces["s"]?.dataKeysOld == [keys[2]])
        bundle.startRotation(device: "d", linked: "s", now: 1)
        let moved = try #require(bundle.spaces["s"])
        #expect(moved.version == 2 && moved.dataKeyNext != nil && moved.idKeyNext != nil)
        #expect(moved.everyKey.contains(keys[0]) && moved.everyKey.contains(keys[2]))
    }

    /// The account moved, and this Mac never heard: from its own request, or from another Mac's.
    @Test(arguments: ["lost answer", "signed out", "signed out, not moved", "synced later"])
    func aMissedMoveIsCaughtUp(_ how: String) async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let passphrase = "a passphrase for the session tests"
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: "")]
        let session = try asVersion1(fixture, profile, passphrase: passphrase)
        session.installsExtensions = false
        fixture.server.accountVersion = 1
        func signIn() async throws {
            try await session.signIn(server: fixture.address, username: "tester", passphrase: passphrase, deviceName: "Test Mac")
        }
        if how == "signed out, not moved" {
            session.forgetToken()
            try await signIn()
        } else {
            fixture.server.losesAnswerTo = "/v2/account/upgrade"
            await #expect(throws: SyncError.self) { try await session.upgradeAccount(passphrase: passphrase) }
            #expect(session.link?.accountVersion == 1 && fixture.server.accountVersion == 2)
            if how == "lost answer" { try await session.upgradeAccount(passphrase: passphrase) }
            if how == "signed out" { session.forgetToken(); try await signIn() }
            if how == "synced later" {
                await #expect(throws: SyncError.wrongVersion) { try await session.sync() }
                session.accountMoved()
                #expect(session.link?.accountVersion == 2 && !session.hasToken)
                try await signIn()
            }
        }
        #expect(session.link?.accountVersion == 2 && session.hasToken && session.isLinked)
        #expect(!session.installsExtensions)
        // The rotation the move started is this Mac's to finish, or another's: with none left, the user says so.
        try await session.sync()
        if session.isRotating { try await session.finishAsOnlyDevice() }
        try await session.sync()
        #expect(!session.isRotating && profile.data.favourites.map(\.title) == ["WebKit"])
        let after = try keys(session)
        #expect(fixture.server.records.allSatisfy { opens($0, with: after.dataKey) })
    }

    @Test func aPassphraseChangeWhoseAnswerIsLostStillCounts() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        let session = try await signedIn(fixture, profile: profile)
        fixture.server.losesAnswerTo = "/v2/account/passphrase"
        await #expect(throws: SyncError.self) {
            try await session.changePassphrase(current: "a passphrase for the session tests", new: "another passphrase for these tests")
        }
        try await session.sync()
        #expect(!session.isRotating)
        profile.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: "")]
        #expect(try await session.sync().sent > 0)
        session.forgetToken()
        try await session.signIn(server: fixture.address, username: "tester", passphrase: "another passphrase for these tests", deviceName: "Test Mac")
        #expect(session.hasToken)
    }

    /// Something unreadable under a record's id doesn't count as the record in a full resync: what is here goes again.
    @Test func damagedRecordsAreSentAgain() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: "")]
        let session = try await signedIn(fixture, profile: profile)
        let id = profile.data.favourites[0].id.uuidString.lowercased()
        let index = try #require(fixture.server.records.firstIndex { $0["id"] as? String == id })
        fixture.server.records[index]["ciphertext"] = Data(count: 64).base64EncodedString()
        // As after a rotation, everything is read from the start.
        session.readsAllAgain()
        try await session.sync()
        let sent = try #require(fixture.server.records.first { $0["id"] as? String == id })
        #expect(opens(sent, with: try keys(session).dataKey))
    }

    @Test func aServerWithoutVersion2IsSaidToBeTooOld() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        fixture.server.protocols = [1]
        await #expect(throws: SyncError.serverTooOld) { try await SyncClient(server: fixture.address).info() }
    }
}

/// A payload the tests write by hand, as a version 2 device would: with the natural key its id comes from. When no key gives
/// that id, the one its other fields say, so a mismatch stays a mismatch.
func keyed(_ payload: [String: JSONValue], _ collection: String, _ id: String, idKey: Data = SyncMergeTests.keys.idKey) -> [String: JSONValue] {
    var payload = payload
    if payload["v"]?.int == 1 { payload["v"] = .int(2) }
    guard SyncEngine.needsKey(collection), payload["key"] == nil else { return payload }
    let said = SyncEngine.naturalKey(collection, .object(payload))
    let names = SyncEngine.settingKeys + ["profile"] + (said.map { [$0] } ?? [])
    payload["key"] = (names.first { SyncCrypto.recordID(idKey: idKey, collection: collection, naturalKey: $0) == id } ?? said).map(JSONValue.string)
    return payload
}
