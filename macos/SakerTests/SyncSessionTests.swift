import Foundation
import Synchronization
import Testing
@testable import Saker

/// SyncSession against a made-up server answered in-process (a URL protocol for `.stub.test` hosts): saving and
/// reloading, Turn Off while a sync waits, and servers that misbehave. No network, Keychain or real profile.
@MainActor
struct SyncSessionTests {
    /// A minimal server: account creation, bundle, records. Each test uses its own host.
    final class StubServer: @unchecked Sendable {
        let lock = NSLock()
        var bundle: [String: Any] = [:]
        var records: [[String: Any]] = []
        var cursor: Int64 = 0
        /// Overrides for GET /v1/records.
        var recordsReply: ((Int64) -> [String: Any])?
        var bundleRevisionOverride: Int64?
        var delay: TimeInterval = 0
        /// Sizes of the record batches posted.
        var posts: [Int] = []
        var removedDevices: [String] = []
        /// Batches refused because they were encrypted with an older bundle.
        var staleRefusals = 0
        /// Refuse a PUT /v1/bundle after this many more succeed, as if the device were cut off.
        var bundlePutsBeforeFailure: Int?
        var kdf: [String: Any] = ["salt": Data(count: 16).base64EncodedString(), "memory": 65536, "iterations": 3]
        /// Answers a request with a raw status, headers and body before anything else.
        var raw: ((URLRequest) -> (Int, [String: String], Data)?)?
        var requests = 0
        /// Every path asked for, version included.
        var paths: [String] = []
        var protocols = [1, 2]
        /// Runs when an account moves to version 2, before the answer.
        var onUpgrade: ((StubServer) -> Void)?
        /// The account's version, when the test cares: requests of the other version are then refused as the real server does.
        var accountVersion: Int?
        /// The next request to this path is carried out, and its answer lost.
        var losesAnswerTo: String?
        /// The body POST /v1/accounts got.
        var accountRequest = Data()

        var revision: Int64 { (bundle["revision"] as? NSNumber)?.int64Value ?? 1 }

        func handle(_ request: URLRequest, body: Data) -> (Int, Any) {
            lock.lock(); defer { lock.unlock() }
            let answer = answer(request, body: body)
            guard losesAnswerTo == request.url!.path else { return answer }
            losesAnswerTo = nil
            return (502, ["error": "gateway", "message": "Lost."])
        }

        private func answer(_ request: URLRequest, body: Data) -> (Int, Any) {
            requests += 1
            let path = request.url!.path.replacingOccurrences(of: "/v2/", with: "/v1/")
            paths.append(request.url!.path)
            let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:]
            if let accountVersion, path != "/v1/info", path != "/v1/prelogin", request.url!.path != "/v2/account/upgrade",
               !request.url!.path.hasPrefix("/v\(accountVersion)/") {
                return path == "/v1/sessions" ? (401, ["error": "unauthorized"]) : (403, ["error": "wrong-version"])
            }
            switch (request.httpMethod ?? "GET", path) {
            case ("GET", "/v1/info"):
                return (200, ["server": "saker-sync", "version": "1", "protocol": protocols, "registration": "invite",
                              "limits": ["recordBytes": 262_144, "batchRecords": 500, "batchBytes": 4_194_304, "accountBytes": 1_073_741_824]])
            case ("POST", "/v1/accounts"):
                accountRequest = body
                bundle = json["bundle"] as? [String: Any] ?? [:]
                bundle["revision"] = 1
                kdf = json["kdf"] as? [String: Any] ?? kdf
                return (201, ["device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d", "token": "token", "expires": "2027-12-14T00:00:00Z"])
            case ("GET", "/v1/bundle"):
                return (200, bundle)
            case ("PUT", "/v1/bundle"):
                guard (json["revision"] as? NSNumber)?.int64Value == revision + 1 else {
                    return (409, ["error": "conflict", "message": "Read it again.", "nonce": bundle["nonce"] ?? "",
                                  "ciphertext": bundle["ciphertext"] ?? "", "revision": revision])
                }
                if let allowed = bundlePutsBeforeFailure {
                    bundlePutsBeforeFailure = allowed - 1
                    if allowed == 0 {
                        bundlePutsBeforeFailure = nil
                        return (503, ["error": "unavailable", "message": "Gone for a moment."])
                    }
                }
                bundle = ["nonce": json["nonce"] ?? "", "ciphertext": json["ciphertext"] ?? "", "revision": revision + 1]
                return (200, bundle)
            case ("POST", "/v1/prelogin"):
                return (200, ["kdf": kdf, "challenge": Data((0..<32).map { _ in UInt8.random(in: 0...255) }).base64EncodedString()])
            case ("POST", "/v1/account/upgrade"):
                guard let proof = json["proof"] as? [String: Any], proof["signature"] is String else { return (400, ["error": "invalid"]) }
                let sent = json["bundle"] as? [String: Any] ?? [:]
                kdf = json["kdf"] as? [String: Any] ?? kdf
                bundle = ["nonce": sent["nonce"] ?? "", "ciphertext": sent["ciphertext"] ?? "", "revision": revision + 1]
                if accountVersion != nil { accountVersion = 2 }
                onUpgrade?(self)
                return (200, ["revision": revision])
            case ("POST", "/v1/sessions"):
                return (200, ["device": "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", "token": "token2", "expires": "2027-12-14T00:00:00Z"])
            case ("POST", "/v1/account/passphrase"):
                let sent = json["bundle"] as? [String: Any] ?? [:]
                kdf = json["kdf"] as? [String: Any] ?? kdf
                bundle = ["nonce": sent["nonce"] ?? "", "ciphertext": sent["ciphertext"] ?? "", "revision": revision + 1]
                return (200, ["revision": revision])
            case ("GET", "/v1/records"):
                let since = Int64(URLComponents(url: request.url!, resolvingAgainstBaseURL: false)?
                    .queryItems?.first { $0.name == "since" }?.value ?? "0") ?? 0
                if let recordsReply { return (200, recordsReply(since)) }
                let page = records.filter { ($0["cursor"] as! Int64) > since }
                return (200, ["records": page, "cursor": cursor, "more": false,
                              "bundleRevision": bundleRevisionOverride.map { bundleRevisionOverride = nil; return $0 } ?? revision, "oldest": 0])
            case ("POST", "/v1/records"):
                // As the real server: the batch must be encrypted with the current bundle, and every record, deletions
                // included, carries a nonce and ciphertext.
                if let sent = (json["bundleRevision"] as? NSNumber)?.int64Value, sent != revision {
                    staleRefusals += 1
                    return (409, ["error": "conflict", "message": "The key bundle has changed.", "bundleRevision": revision])
                }
                let batch = json["records"] as? [[String: Any]] ?? []
                guard batch.allSatisfy({ $0["nonce"] is String && $0["ciphertext"] is String }) else {
                    return (400, ["error": "invalid", "message": "A record has no ciphertext."])
                }
                posts.append(batch.count)
                for var record in batch {
                    if let condition = (record["ifCursor"] as? NSNumber)?.int64Value {
                        let current = records.first { $0["collection"] as? String == record["collection"] as? String && $0["id"] as? String == record["id"] as? String }
                        guard (current?["cursor"] as? Int64 ?? 0) == condition else { continue }
                        record["ifCursor"] = nil
                    }
                    cursor += 1
                    record["cursor"] = cursor
                    records.removeAll { $0["collection"] as? String == record["collection"] as? String && $0["id"] as? String == record["id"] as? String }
                    records.append(record)
                }
                return (200, ["cursor": cursor])
            case ("DELETE", "/v1/sessions/current"):
                return (204, [:])
            case ("GET", "/v1/devices"):
                return (200, [["id": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d", "name": "Test Mac", "platform": "macos",
                               "created": "2026-12-14T00:00:00Z", "lastSeen": "2026-12-14T00:00:00Z", "current": true]])
            case ("DELETE", _) where path.hasPrefix("/v1/devices/"):
                removedDevices.append(String(path.dropFirst("/v1/devices/".count)))
                return (204, [:])
            default:
                return (404, ["error": "not-found", "message": "No such thing."])
            }
        }
    }

    final class StubProtocol: URLProtocol, @unchecked Sendable {
        static let servers = Mutex<[String: StubServer]>([:])

        override class func canInit(with request: URLRequest) -> Bool { request.url?.host()?.hasSuffix(".stub.test") == true }
        override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

        override func startLoading() {
            guard let host = request.url?.host(), let server = Self.servers.withLock({ $0[host] }) else {
                client?.urlProtocol(self, didFailWithError: URLError(.cannotFindHost))
                return
            }
            var body = request.httpBody ?? Data()
            if let stream = request.httpBodyStream {
                stream.open()
                var buffer = [UInt8](repeating: 0, count: 65_536)
                while stream.hasBytesAvailable {
                    let read = stream.read(&buffer, maxLength: buffer.count)
                    if read <= 0 { break }
                    body.append(buffer, count: read)
                }
                stream.close()
            }
            let request = self.request, sent = body
            let respond: @Sendable () -> Void = { [self] in
                var (status, object) = (0, Any?.none as Any)
                var headers = ["Content-Type": "application/json"], data = Data()
                if let (rawStatus, rawHeaders, rawBody) = server.lock.withLock({ server.raw?(request) }) {
                    (status, headers, data) = (rawStatus, rawHeaders, rawBody)
                } else {
                    (status, object) = server.handle(request, body: sent)
                    data = status == 204 ? Data() : (try? JSONSerialization.data(withJSONObject: object)) ?? Data()
                }
                let response = HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: "HTTP/1.1", headerFields: headers)!
                if (300..<400).contains(status), let location = headers["Location"], let target = URL(string: location) {
                    // A redirect: URLSession asks the session's delegate whether to follow it.
                    var next = request
                    next.url = target
                    client?.urlProtocol(self, wasRedirectedTo: next, redirectResponse: response)
                }
                client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
                client?.urlProtocol(self, didLoad: data)
                client?.urlProtocolDidFinishLoading(self)
            }
            if server.delay > 0 {
                DispatchQueue.global().asyncAfter(deadline: .now() + server.delay, execute: respond)
            } else {
                respond()
            }
        }

        override func stopLoading() {}
    }

    final class MemoryProfile: SyncLocalStore {
        var data = SyncLocalData(favourites: [], readingList: [], settings: BrowserSettings(), profileName: "Personal", profileColour: "blue")
        /// Like the Profiles window refusing a name another profile has.
        var refusedNames: Set<String> = []
        /// Like a full disk.
        var cannotSave = false
        func saveNow() -> Bool { !cannotSave }
        var syncData: SyncLocalData { data }
        func applySyncData(_ data: SyncLocalData) {
            var applied = data
            if refusedNames.contains(data.profileName) { applied.profileName = self.data.profileName }
            self.data = applied
        }
    }

    struct Fixture {
        let server: StubServer
        let folder: URL
        let secrets = MemorySyncSecretStore()
        let address: SyncServerAddress
    }

    func fixture() throws -> Fixture {
        SyncClient.testProtocols.withLock { $0 = [StubProtocol.self] }
        let host = "s\(UUID().uuidString.prefix(8).lowercased()).stub.test"
        let server = StubServer()
        StubProtocol.servers.withLock { $0[host] = server }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-sync-session-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return Fixture(server: server, folder: folder, address: SyncServerAddress(url: URL(string: "https://\(host)/")!, pin: nil))
    }

    func signedIn(_ fixture: Fixture, profile: MemoryProfile) async throws -> SyncSession {
        let session = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets,
                                  secretAccount: "test", local: profile)
        try await session.createAccount(server: fixture.address, username: "tester", invite: "INVITE",
                                        passphrase: "a passphrase for the session tests", deviceName: "Test Mac")
        try await session.commitFirstSync(try await session.prepareFirstSync())
        return session
    }

    @Test func stateSurvivesARestartAndKeepsSyncing() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: "")]
        let first = try await signedIn(fixture, profile: profile)
        let before = try #require(first.state)
        #expect(before.lastSync != nil && before.merged == true && !before.records.isEmpty)

        // A new launch: the file is read (not set aside), and the keys come from the store.
        let second = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets,
                                 secretAccount: "test", local: profile)
        let names = try FileManager.default.contentsOfDirectory(atPath: fixture.folder.path)
        #expect(!names.contains { $0.contains("damaged") })
        #expect(second.link == first.link)
        try second.loadSecrets()
        #expect(second.isLinked && second.hasToken && !second.needsFirstSync)
        let after = try #require(second.state)
        #expect(after.cursor == before.cursor && after.clock == before.clock && after.records == before.records)
        #expect(abs(try #require(after.lastSync).timeIntervalSince(try #require(before.lastSync))) < 1)

        profile.data.favourites.append(BookmarkRecord(title: "Swift", url: "https://swift.org/", folder: ""))
        second.captureLocalChanges()
        let report = try await second.sync()
        #expect(report.sent == 1)
        // It read everything up to its own upload (which comes back, unchanged, next time).
        #expect(second.state?.cursor == fixture.server.cursor - 1)
        #expect(second.state?.records.values.allSatisfy { !$0.dirty } == true)
    }

    /// A favourites file that was damaged, or gone, opens as an empty list: that must not empty the account.
    @Test(arguments: [true, false]) func lostFavouritesComeBack(damaged: Bool) async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: "")]
        _ = try await signedIn(fixture, profile: profile)

        profile.data.favourites = []
        let next = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets, secretAccount: "test", local: profile)
        // Nothing was lost in the Reading List, which never had anything.
        #expect(!next.startAgain(damaged: [], missing: [SyncEngine.readingList]))
        #expect(next.startAgain(damaged: damaged ? [SyncEngine.favourites] : [], missing: damaged ? [] : [SyncEngine.favourites]))
        // Also after another launch, before anything was synced.
        SyncSession.waitForSaves()
        let session = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets, secretAccount: "test", local: profile)
        try session.loadSecrets()
        #expect(session.needsFirstSync)
        let plan = try await session.prepareFirstSync()
        #expect(plan.downloads[SyncEngine.favourites] == 1)
        try await session.commitFirstSync(plan)
        #expect(profile.data.favourites.map(\.title) == ["WebKit"])
    }

    /// The state never says more than the profile on disk has: that would look like deletions after a crash.
    @Test func theStateWaitsForTheProfile() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile(), file = fixture.folder.appendingPathComponent("sync.json")
        let session = try await signedIn(fixture, profile: profile)
        SyncSession.waitForSaves()
        let before = try Data(contentsOf: file)
        profile.cannotSave = true
        profile.data.favourites = [BookmarkRecord(title: "New", url: "https://new.example/", folder: "")]
        session.captureLocalChanges()
        SyncSession.waitForSaves()
        #expect(try Data(contentsOf: file) == before)
        profile.cannotSave = false
        session.save()
        SyncSession.waitForSaves()
        #expect(try Data(contentsOf: file) != before)
    }

    @Test func aDamagedFileIsNoted() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-damaged-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        try Data("not json".utf8).write(to: folder.appendingPathComponent("bookmarks.json"))
        let store = ProfileStore(directory: folder)
        #expect(store.damaged == [.bookmarks] && store.missing.contains(.readingList))
        // What sync is told about is written when it asks.
        store.syncObserver = { #expect(store.flush(only: [.settings])) }
        store.settings.homePage = "https://start.example/"
        let saved = try String(contentsOf: folder.appendingPathComponent("settings.json"), encoding: .utf8)
        #expect(saved.contains("start.example"))
    }

    @Test func turningOffDuringASyncWritesNothingBack() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        let session = try await signedIn(fixture, profile: profile)
        fixture.server.delay = 0.5
        profile.data.favourites = [BookmarkRecord(title: "Late", url: "https://late.example/", folder: "")]
        session.captureLocalChanges()
        let running = Task { try await session.sync() }
        try await Task.sleep(for: .milliseconds(100))
        await session.turnOff()
        let outcome = await running.result
        #expect(throws: SyncError.cancelled) { try outcome.get() }
        #expect(session.link == nil && session.engine == nil)
        #expect(try fixture.secrets.load("test") == nil)
        #expect(!FileManager.default.fileExists(atPath: fixture.folder.appendingPathComponent("sync.json").path))
        #expect(profile.data.favourites.map(\.title) == ["Late"])
    }

    @Test func aStalledCursorOrOlderKeysAreErrors() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await signedIn(fixture, profile: MemoryProfile())
        let cursor = try #require(session.state).cursor

        // "more" without moving on would loop for ever.
        fixture.server.recordsReply = { since in ["records": [], "cursor": since, "more": true, "bundleRevision": 1, "oldest": 0] }
        await #expect(throws: SyncError.badResponse) { try await session.sync() }

        // A bundle revision lower than this device has seen: refused, and the token is kept.
        fixture.server.recordsReply = nil
        fixture.server.bundleRevisionOverride = 0
        await #expect(throws: SyncError.bundleRollback) { try await session.sync() }
        #expect(session.hasToken && session.state?.cursor == cursor)
    }

    @Test func aRefusedProfileNameIsNotSentBack() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        // Another device named the space "Work"; here another profile is already called that.
        let other = MemoryProfile()
        other.data.profileName = "Work"
        _ = try await signedIn(fixture, profile: other)
        let profile = MemoryProfile()
        profile.refusedNames = ["Work"]
        // A second device of the same account: the same link and keys, a fresh merge.
        let stored = try fixture.secrets.load("test")
        try fixture.secrets.save(try #require(stored), "second")
        let linked = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets,
                                 secretAccount: "second", local: profile)
        try linked.loadSecrets()
        try await linked.commitFirstSync(try await linked.prepareFirstSync())
        #expect(profile.data.profileName == "Personal")
        // Nothing waits to be sent for the profile, and the server still has "Work".
        linked.captureLocalChanges()
        #expect(!(try #require(linked.engine)).state.records.values.contains { $0.collection == SyncEngine.profile && $0.dirty })
        let profileRecords = fixture.server.records.filter { $0["collection"] as? String == SyncEngine.profile }
        #expect(profileRecords.count == 1)
        // Renaming it here later does send it.
        profile.data.profileName = "Office"
        linked.captureLocalChanges()
        #expect((try #require(linked.engine)).state.records.values.contains { $0.collection == SyncEngine.profile && $0.dirty })
    }

    // MARK: History, tabs, addresses

    func record(_ fixture: Fixture, _ collection: String) -> [[String: Any]] {
        fixture.server.lock.withLock { fixture.server.records.filter { $0["collection"] as? String == collection } }
    }

    @Test func aLargeHistoryGoesUpInBatches() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.settings.historyRetentionDays = 0
        let start = Date().addingTimeInterval(-86_400)
        profile.data.history = (0..<1_234).map { HistoryRecord(url: "https://site.example/\($0)", title: "Page \($0)", visited: start.addingTimeInterval(Double($0))) }
        let session = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets,
                                  secretAccount: "test", local: profile)
        try await session.createAccount(server: fixture.address, username: "tester", invite: "INVITE",
                                        passphrase: "a passphrase for the session tests", deviceName: "Test Mac")
        let plan = try await session.prepareFirstSync()
        #expect(plan.uploads[SyncEngine.history] == 1_234)
        fixture.server.posts = []
        try await session.commitFirstSync(plan)
        let visits = record(fixture, SyncEngine.history)
        #expect(visits.count == 1_234)
        #expect(fixture.server.posts.prefix(3) == [500, 500, 234])
        #expect(fixture.server.posts.allSatisfy { $0 <= 500 })
        #expect(session.state?.history?.known.count == 1_234)

        // Deleting a page here deletes its visit; clearing writes the command after the deletions.
        let gone = try #require(profile.data.history.first)
        profile.data.history.removeFirst()
        session.historyDeleted([gone.id])
        let after = start.addingTimeInterval(1_000)
        profile.data.history.removeAll { $0.visited >= after }
        session.historyCleared(after: after, before: Date())
        try await session.sync()
        let deleted = record(fixture, SyncEngine.history).filter { $0["deleted"] as? Bool == true }
        #expect(deleted.count == 1 + 234)
        let command = try #require(record(fixture, SyncEngine.settings).first { $0["id"] as? String == session.engine?.historyClearID })
        #expect((command["cursor"] as? Int64 ?? 0) > (deleted.compactMap { $0["cursor"] as? Int64 }.max() ?? .max))

        // A restart reads the compact history state back.
        let again = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets,
                                secretAccount: "test", local: profile)
        try again.loadSecrets()
        #expect(again.state?.history == session.state?.history)
        let report = try await again.sync()
        #expect(report.sent == 0)
    }

    @Test func tabsAndAddressesFromASessionAndTheirCleanUp() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.addresses = [AddressCard(givenName: "Jack", familyName: "Ford", addressLine1: "1 Secret Lane", city: "Leeds")]
        profile.data.tabs = [SyncTabWindow(tabs: [SyncTab(title: "WebKit", url: "https://webkit.org/")])]
        let session = try await signedIn(fixture, profile: profile)
        let engine = try #require(session.engine)
        #expect(record(fixture, SyncEngine.addresses).count == 1)
        #expect(record(fixture, SyncEngine.tabs).first?["id"] as? String == engine.tabsID)
        // Saved addresses aren't in the state file in the clear.
        SyncSession.waitForSaves()
        let file = try String(contentsOf: fixture.folder.appendingPathComponent("sync.json"), encoding: .utf8)
        #expect(!file.contains("Secret Lane") && !file.contains("Leeds"))

        // Another device's tabs arrive; removing that device removes them.
        let other = engine.tabsID(for: "other-device")
        let payload = JSONValue.object(["v": .int(1), "changed": .string(SyncMergeTests.stamp(SyncMergeTests.soon, "other-device")), "deviceName": .string("Other Mac"),
                                        "platform": .string("macos"),
                                        "windows": .array([.object(["tabs": .array([.object(["title": .string("Elsewhere"), "url": .string("https://elsewhere.example/")])])])])])
        let sealed = try SyncCrypto.seal(JSONValue.object(keyed(payload.object!, SyncEngine.tabs, other, idKey: engine.keys.idKey)).canonicalData, key: engine.keys.dataKey,
                                         aad: SyncCrypto.recordAAD(space: engine.space, collection: SyncEngine.tabs, id: other))
        fixture.server.lock.withLock {
            fixture.server.cursor += 1
            fixture.server.records.append(["space": engine.space, "collection": SyncEngine.tabs, "id": other, "deleted": false,
                                           "nonce": sealed.nonce.base64EncodedString(), "ciphertext": sealed.ciphertext.base64EncodedString(),
                                           "cursor": fixture.server.cursor, "device": "other-device"])
        }
        try await session.sync()
        #expect(session.otherDevices.map(\.name) == ["Other Mac"])
        try await session.removeDevice("other-device")
        #expect(fixture.server.removedDevices == ["other-device"])
        try await session.sync()
        #expect(session.otherDevices.isEmpty)
        #expect(record(fixture, SyncEngine.tabs).first { $0["id"] as? String == other }?["deleted"] as? Bool == true)

        // Turning sync off takes this device's tabs out of the space.
        await session.turnOff()
        #expect(record(fixture, SyncEngine.tabs).first { $0["id"] as? String == engine.tabsID }?["deleted"] as? Bool == true)
        #expect(profile.data.addresses?.count == 1)
    }

    @Test func aRestoredServerGetsEverythingBackAndNothingIsLost() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.settings.historyRetentionDays = 0
        profile.data.favourites = [BookmarkRecord(title: "Fav", url: "https://fav.example/", folder: "")]
        profile.data.history = [HistoryRecord(url: "https://recent.example/", title: "Recent", visited: Date().addingTimeInterval(-60))]
        let session = try await signedIn(fixture, profile: profile)
        // Read back its own uploads, so its cursor is past them.
        try await session.sync()
        #expect((session.state?.cursor ?? 0) > 0)
        let kept = profile.data

        // The server comes back from a backup taken before any of it: empty, with cursors 2^32 ahead (spec 7.7).
        let server = fixture.server
        server.lock.withLock {
            server.records = []
            server.cursor += 1 << 32
        }
        let oldest = server.lock.withLock { server.cursor }
        server.recordsReply = { [unowned server] since in
            ["records": server.records.filter { ($0["cursor"] as! Int64) > since }, "cursor": server.cursor, "more": false,
             "bundleRevision": 1, "oldest": oldest]
        }
        try await session.sync()
        #expect(profile.data == kept)
        let collections = server.lock.withLock { server.records.compactMap { $0["collection"] as? String } }
        #expect(collections.contains(SyncEngine.favourites) && collections.contains(SyncEngine.history))
    }

    @Test func theFirstSyncSaysWhatAShorterRetentionRemoves() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let first = MemoryProfile()
        first.data.settings.historyRetentionDays = 30
        _ = try await signedIn(fixture, profile: first)
        let stored = try fixture.secrets.load("test")
        try fixture.secrets.save(try #require(stored), "second")
        let second = MemoryProfile()
        second.data.settings.historyRetentionDays = 0
        second.data.history = [HistoryRecord(url: "https://old.example/", title: "Old", visited: Date().addingTimeInterval(-60 * 86_400)),
                               HistoryRecord(url: "https://new.example/", title: "New", visited: Date().addingTimeInterval(-86_400))]
        let linked = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets,
                                 secretAccount: "second", local: second)
        try linked.loadSecrets()
        let plan = try await linked.prepareFirstSync()
        #expect(plan.prunedVisits == 1 && plan.retentionDays == 30)
    }

    // MARK: A hostile server (security review 2026-12-16)

    @Test func weakKeyParametersFromTheServerAreRefused() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = SyncSession(file: nil, secretStore: fixture.secrets, secretAccount: "test", local: MemoryProfile())
        for kdf: [String: Any] in [["salt": Data(count: 16).base64EncodedString(), "memory": 19456, "iterations": 2],
                                   ["salt": Data(count: 16).base64EncodedString(), "memory": 65536, "iterations": 2],
                                   ["salt": Data(count: 8).base64EncodedString(), "memory": 65536, "iterations": 3]] {
            fixture.server.kdf = kdf
            await #expect(throws: SyncCrypto.CryptoError.unsupportedParameters) {
                try await session.signIn(server: fixture.address, username: "tester", passphrase: "a passphrase for the session tests",
                                         deviceName: "Test Mac")
            }
        }
        #expect(session.link == nil)
    }

    @Test func aBundleWhoseRevisionWasChangedIsRefused() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await signedIn(fixture, profile: MemoryProfile())
        // The server relabels the bundle it has (revision 1 inside) as revision 2.
        fixture.server.lock.withLock { fixture.server.bundle["revision"] = Int64(2) }
        await #expect(throws: SyncError.bundleMismatch) { try await session.sync() }
        #expect(session.link?.bundleRevision == 1)
    }

    @Test func redirectsAreNotFollowed() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await signedIn(fixture, profile: MemoryProfile())
        let elsewhere = try self.fixture()
        defer { try? FileManager.default.removeItem(at: elsewhere.folder) }
        let target = elsewhere.address.url.appendingPathComponent("v2/devices").absoluteString
        fixture.server.raw = { request in
            request.url?.path == "/v2/devices" ? (302, ["Location": target, "Content-Type": "application/json"], Data("{}".utf8)) : nil
        }
        do {
            _ = try await session.devices()
            Issue.record("A redirect was followed")
        } catch SyncError.server(let status, _, _, _) {
            #expect(status == 302)
        }
        // The token never went to the other host.
        #expect(elsewhere.server.lock.withLock { elsewhere.server.requests } == 0)
    }

    @Test func oversizedResponsesAndEventLinesAreRefused() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let session = try await signedIn(fixture, profile: MemoryProfile())
        let huge = Data("[".utf8) + Data(repeating: 0x20, count: SyncClient.responseLimit + 10) + Data("]".utf8)
        fixture.server.raw = { request in request.url?.path == "/v2/devices" ? (200, ["Content-Type": "application/json"], huge) : nil }
        await #expect(throws: SyncError.tooMuchData) { try await session.devices() }

        let line = Data("data: ".utf8) + Data(repeating: 0x61, count: SyncClient.eventLineLimit * 2)
        fixture.server.raw = { request in request.url?.path == "/v2/events" ? (200, ["Content-Type": "text/event-stream"], line) : nil }
        let events = try await (try #require(session.client)).events()
        await #expect(throws: SyncError.badResponse) { for try await _ in events {} }
    }

    @Test func serverErrorTextIsShortAndClean() {
        let response = HTTPURLResponse(url: URL(string: "https://x.stub.test/")!, statusCode: 403, httpVersion: nil, headerFields: nil)!
        let message = "Locked\u{202E}txt.exe\u{0007}\n" + String(repeating: "x", count: 1000)
        let body = try! JSONSerialization.data(withJSONObject: ["error": "forbidden\u{202E}", "message": message])
        let error = SyncError.from(status: 403, data: body, response: response)
        guard case .server(403, let code, let text, _) = error else { Issue.record("not a server error"); return }
        #expect(code == "" && text.count <= 160 && text.hasPrefix("Lockedtxt.exe"))
        #expect(!text.unicodeScalars.contains { SyncEngine.isUnsafe($0) })
        let shown = error.localizedDescription
        #expect(shown.count < 260 && !shown.unicodeScalars.contains { SyncEngine.isUnsafe($0) })
        #expect(!error.logDescription.contains("Locked") && error.logDescription.contains("403"))
    }

    // MARK: Key rotation (spec 3.5)

    func opens(_ record: [String: Any], with key: Data) -> Bool {
        guard let nonce = (record["nonce"] as? String).flatMap({ Data(base64Encoded: $0) }),
              let ciphertext = (record["ciphertext"] as? String).flatMap({ Data(base64Encoded: $0) }),
              let space = record["space"] as? String, let collection = record["collection"] as? String, let id = record["id"] as? String else { return false }
        return (try? SyncCrypto.open(.init(nonce: nonce, ciphertext: ciphertext), key: key,
                                     aad: SyncCrypto.recordAAD(space: space, collection: collection, id: id))) != nil
    }

    func keys(_ session: SyncSession) throws -> SyncSpaceKeys { try #require(session.engine).keys }

    /// Another device of the same account and space: the first one's state file under a device id of its own.
    private func secondDevice(_ fixture: Fixture) throws {
        SyncSession.waitForSaves()
        let text = try String(contentsOf: fixture.folder.appendingPathComponent("sync.json"), encoding: .utf8)
        try text.replacingOccurrences(of: "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d", with: "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d")
            .write(to: fixture.folder.appendingPathComponent("second.json"), atomically: true, encoding: .utf8)
    }

    @Test func removingADeviceRotatesTheDataKeys() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: "")]
        profile.data.history = [HistoryRecord(url: "https://visit.example/", title: "Visit", visited: Date().addingTimeInterval(-60))]
        profile.data.addresses = [AddressCard(givenName: "Ada", city: "London")]
        let session = try await signedIn(fixture, profile: profile)
        // A deletion is on the server too, and must survive the rotation as an authentic one.
        profile.data.history = []
        session.historyDeleted(Set(session.state?.history?.known.keys.map { $0 } ?? []))
        try await session.sync()
        // A second device of the account, still with the old keys.
        try fixture.secrets.save(try #require(try fixture.secrets.load("test")), "second")
        try secondDevice(fixture)
        let other = MemoryProfile()
        let second = SyncSession(file: fixture.folder.appendingPathComponent("second.json"), secretStore: fixture.secrets,
                                 secretAccount: "second", local: other)
        try second.loadSecrets()
        try await second.commitFirstSync(try await second.prepareFirstSync())
        let old = try keys(session)
        let revision = try #require(session.link).bundleRevision

        try await session.removeDevice("lost-device")
        let new = try keys(session)
        #expect(new.dataKey != old.dataKey && new.dataKeyNext == nil && new.idKey != old.idKey && new.idKeyNext == nil)
        #expect(session.link?.bundleRevision == revision + 2 && session.link?.rotationPending == nil)
        let records = fixture.server.lock.withLock { fixture.server.records }
        #expect(!records.isEmpty && records.allSatisfy { opens($0, with: new.dataKey) && !opens($0, with: old.dataKey) })
        #expect(records.contains { $0["deleted"] as? Bool == true })
        // The address kept at rest in the state file still opens after the key changed.
        let reloaded = SyncSession(file: fixture.folder.appendingPathComponent("sync.json"), secretStore: fixture.secrets,
                                   secretAccount: "test", local: profile)
        SyncSession.waitForSaves()
        try reloaded.loadSecrets()
        #expect(reloaded.state?.records.values.contains { $0.collection == SyncEngine.addresses && $0.payload != nil } == true)

        // The other device picks the new bundle up, reads what is written with the new key, and writes with it.
        profile.data.favourites.append(BookmarkRecord(title: "After", url: "https://after.example/", folder: ""))
        session.captureLocalChanges()
        try await session.sync()
        try await second.sync()
        #expect(Set(other.data.favourites.map(\.title)) == ["WebKit", "After"])
        #expect(try keys(second) == new)
        other.data.favourites.append(BookmarkRecord(title: "From second", url: "https://second.example/", folder: ""))
        second.captureLocalChanges()
        try await second.sync()
        try await session.sync()
        #expect(profile.data.favourites.contains { $0.title == "From second" })
        #expect(fixture.server.lock.withLock { fixture.server.records }.allSatisfy { opens($0, with: new.dataKey) })
        #expect(session.lastSkipped == 0 && second.lastSkipped == 0)
    }

    @Test func anInterruptedRotationFinishesAndConcurrentWritesAreKept() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "One", url: "https://one.example/", folder: "")]
        let session = try await signedIn(fixture, profile: profile)
        try fixture.secrets.save(try #require(try fixture.secrets.load("test")), "second")
        try secondDevice(fixture)
        let other = MemoryProfile()
        let second = SyncSession(file: fixture.folder.appendingPathComponent("second.json"), secretStore: fixture.secrets,
                                 secretAccount: "second", local: other)
        try second.loadSecrets()
        try await second.commitFirstSync(try await second.prepareFirstSync())
        let old = try keys(session)

        // The device removing another is cut off after re-encrypting, before the new key replaces the old.
        fixture.server.bundlePutsBeforeFailure = 1
        await #expect(throws: SyncError.self) { try await session.removeDevice("lost-device") }
        let next = try #require(try keys(session).dataKeyNext)
        #expect(try keys(session).dataKey == old.dataKey && session.link?.rotationPending == nil)

        // Meanwhile the second device, which hasn't seen the new bundle (it changed just after it read the records),
        // writes with the old key: refused, so it reads the bundle again and writes with the next key.
        other.data.favourites.append(BookmarkRecord(title: "Two", url: "https://two.example/", folder: ""))
        second.captureLocalChanges()
        let refusals = fixture.server.lock.withLock { fixture.server.staleRefusals }
        fixture.server.bundleRevisionOverride = try #require(second.link).bundleRevision
        try await second.sync()
        fixture.server.bundleRevisionOverride = nil
        #expect(fixture.server.lock.withLock { fixture.server.staleRefusals } > refusals)
        #expect(try keys(second).dataKeyNext == next)
        // Another device doesn't take over a rotation that has just started...
        try await second.sync()
        #expect(try keys(second).dataKeyNext == next)

        // ...and the device that started it finishes it at its next sync.
        try await session.sync()
        #expect(try keys(session).dataKey == next && keys(session).dataKeyNext == nil)
        try await second.sync()
        #expect(try keys(second).dataKey == next)
        #expect(Set(profile.data.favourites.map(\.title)) == ["One", "Two"] && Set(other.data.favourites.map(\.title)) == ["One", "Two"])
        #expect(fixture.server.lock.withLock { fixture.server.records }.allSatisfy { opens($0, with: next) })
    }

    @Test func aStalledRotationIsTakenOverAfterAWhile() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "One", url: "https://one.example/", folder: "")]
        let session = try await signedIn(fixture, profile: profile)
        let masterKey = try #require(try fixture.secrets.load("test")).masterKey
        // It has been in the space since before the rotation started.
        session.joinedLongAgo()
        // Another device started a rotation 20 minutes ago and was never seen again.
        func startElsewhere(minutesAgo: Int64) throws {
            let wrapped = fixture.server.lock.withLock { fixture.server.bundle }
            let current = SyncAPI.Bundle(nonce: Data(base64Encoded: wrapped["nonce"] as! String)!,
                                         ciphertext: Data(base64Encoded: wrapped["ciphertext"] as! String)!,
                                         revision: (wrapped["revision"] as? NSNumber)?.int64Value)
            var bundle = try SyncBundle.open(current, masterKey: masterKey, version: 2)
            bundle.startRotation(device: "gone-device", linked: session.link?.space, now: SyncSession.nowMillis - minutesAgo * 60_000)
            let sealed = try bundle.seal(masterKey: masterKey, revision: (current.revision ?? 0) + 1)
            fixture.server.lock.withLock {
                fixture.server.bundle = ["nonce": sealed.nonce.base64EncodedString(), "ciphertext": sealed.ciphertext.base64EncodedString(),
                                         "revision": sealed.revision!]
            }
        }
        try startElsewhere(minutesAgo: 1)
        try await session.sync()
        let young = try #require(try keys(session).dataKeyNext)
        // (Starting again gives the young rotation up for a fresh key, which this device must finish with.)
        try startElsewhere(minutesAgo: 20)
        try await session.sync()
        let final = try keys(session)
        #expect(final.dataKey != young && final.dataKeyNext == nil && final.dataKeysOld.isEmpty)
        #expect(fixture.server.lock.withLock { fixture.server.records }.allSatisfy { opens($0, with: final.dataKey) && !opens($0, with: young) })
    }

    // MARK: Rotations given up, failures and overlaps (review of the rotation work)

    func secondSession(_ fixture: Fixture, _ profile: MemoryProfile) async throws -> SyncSession {
        try fixture.secrets.save(try #require(try fixture.secrets.load("test")), "second")
        try secondDevice(fixture)
        let second = SyncSession(file: fixture.folder.appendingPathComponent("second.json"), secretStore: fixture.secrets,
                                 secretAccount: "second", local: profile)
        try second.loadSecrets()
        return second
    }

    /// The space's keys in the bundle the session keeps in its store.
    func currentBundleKeys(_ session: SyncSession) throws -> SyncSpaceKeys {
        let stored = try #require(try session.secretStore.load(session.secretAccount))
        let space = try #require(session.link?.space)
        var keys = try #require(try SyncBundle(plaintext: stored.bundle).spaces[space])
        keys.deviceKey = stored.localKey
        return keys
    }

    /// A removal while an earlier rotation is still under way: the earlier key (which the first removed device, or a
    /// second one, may have seen) is given up for a fresh one, and records sealed with it end up under the fresh key.
    @Test func aRotationUnderWayIsGivenUpForAFreshKey() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "One", url: "https://one.example/", folder: "")]
        let session = try await signedIn(fixture, profile: profile)
        let other = MemoryProfile()
        let second = try await secondSession(fixture, other)
        try await second.commitFirstSync(try await second.prepareFirstSync())
        let original = try keys(session).dataKey

        // The first removal re-encrypts, then is cut off before finishing.
        fixture.server.bundlePutsBeforeFailure = 1
        await #expect(throws: SyncError.self) { try await session.removeDevice("lost-one") }
        let first = try #require(try keys(session).dataKeyNext)
        // The other device writes with that key meanwhile.
        other.data.favourites.append(BookmarkRecord(title: "Two", url: "https://two.example/", folder: ""))
        second.captureLocalChanges()
        try await second.sync()
        #expect(try keys(second).dataKeyNext == first)

        // A second removal: a fresh key, never the pending one.
        try await session.removeDevice("lost-two")
        let final = try keys(session)
        #expect(final.dataKey != first && final.dataKey != original && final.dataKeyNext == nil && final.dataKeysOld.isEmpty)
        let records = fixture.server.lock.withLock { fixture.server.records }
        #expect(records.allSatisfy { opens($0, with: final.dataKey) && !opens($0, with: first) && !opens($0, with: original) })
        try await second.sync()
        try await session.sync()
        #expect(Set(profile.data.favourites.map(\.title)) == ["One", "Two"] && Set(other.data.favourites.map(\.title)) == ["One", "Two"])
        #expect(try keys(second) == final)
    }

    /// A passphrase change while a rotation is under way: the pending key was wrapped with the old passphrase's
    /// masterKey, so it is given up too.
    @Test func aPassphraseChangeGivesUpAPendingRotation() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "One", url: "https://one.example/", folder: "")]
        let session = try await signedIn(fixture, profile: profile)
        try await session.beginRotation()
        let pending = try #require(try keys(session).dataKeyNext)
        try await session.changePassphrase(current: "a passphrase for the session tests", new: "a brand new passphrase for the tests")
        let final = try keys(session)
        #expect(final.dataKey != pending && final.dataKeyNext == nil)
        #expect(fixture.server.lock.withLock { fixture.server.records }.allSatisfy { opens($0, with: final.dataKey) && !opens($0, with: pending) })
    }

    /// A rotation that fails doesn't keep this device's changes from going up; its error is reported after.
    @Test func aFailingRotationDoesNotHoldUpUploads() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        let session = try await signedIn(fixture, profile: profile)
        try await session.beginRotation()
        fixture.server.bundlePutsBeforeFailure = 0
        profile.data.favourites = [BookmarkRecord(title: "Sent anyway", url: "https://sent.example/", folder: "")]
        session.captureLocalChanges()
        await #expect(throws: SyncError.self) { try await session.sync() }
        let next = try #require(try keys(session).dataKeyNext)
        let favourites = fixture.server.lock.withLock { fixture.server.records.filter { $0["collection"] as? String == SyncEngine.favourites } }
        #expect(favourites.count == 1 && favourites.allSatisfy { opens($0, with: next) })
        #expect(session.state?.records.values.allSatisfy { !$0.dirty } == true)
        // The next sync finishes it.
        try await session.sync()
        #expect(try keys(session).dataKey == next && keys(session).dataKeyNext == nil)
    }

    /// A stored record larger than the server now takes can't be sealed again; the rotation goes on without it.
    @Test func anOversizeRecordDoesNotStallTheRotation() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "One", url: "https://one.example/", folder: "")]
        let session = try await signedIn(fixture, profile: profile)
        let engine = try #require(session.engine)
        let big = try SyncCrypto.seal(Data(repeating: 0x41, count: 300_000), key: engine.keys.dataKey,
                                      aad: SyncCrypto.recordAAD(space: engine.space, collection: "future", id: "big"))
        fixture.server.lock.withLock {
            fixture.server.cursor += 1
            fixture.server.records.append(["space": engine.space, "collection": "future", "id": "big", "deleted": false,
                                           "nonce": big.nonce.base64EncodedString(), "ciphertext": big.ciphertext.base64EncodedString(),
                                           "cursor": fixture.server.cursor, "device": "elsewhere"])
        }
        try await session.removeDevice("lost")
        let final = try keys(session)
        #expect(final.dataKeyNext == nil && final.dataKey != engine.keys.dataKey)
        let records = fixture.server.lock.withLock { fixture.server.records }
        #expect(records.filter { $0["id"] as? String != "big" }.allSatisfy { opens($0, with: final.dataKey) })
        #expect(fixture.server.posts.allSatisfy { $0 <= 500 })
    }

    /// Removing a device while the first sync is committing: the merge doesn't write the old keys back.
    @Test func aRemovalDuringTheFirstSyncKeepsTheNewKeys() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "One", url: "https://one.example/", folder: "")]
        _ = try await signedIn(fixture, profile: profile)
        let other = MemoryProfile()
        other.data.favourites = [BookmarkRecord(title: "Two", url: "https://two.example/", folder: "")]
        let second = try await secondSession(fixture, other)
        let plan = try await second.prepareFirstSync()
        fixture.server.delay = 0.05
        async let committed: Void = second.commitFirstSync(plan)
        async let removed: Void = second.removeDevice("lost")
        _ = try await (committed, removed)
        fixture.server.delay = 0
        try await second.sync()
        let final = try currentBundleKeys(second)
        #expect(try keys(second) == final && final.dataKeyNext == nil)
        #expect(fixture.server.lock.withLock { fixture.server.records }.allSatisfy { opens($0, with: final.dataKey) })
    }

    /// A passphrase change while a sync is finishing a rotation: they run one after the other, so the sync never opens
    /// the new bundle with the old masterKey.
    @Test func aPassphraseChangeDuringASyncWaitsForIt() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.folder) }
        let profile = MemoryProfile()
        profile.data.favourites = [BookmarkRecord(title: "One", url: "https://one.example/", folder: "")]
        let session = try await signedIn(fixture, profile: profile)
        try await session.beginRotation()
        fixture.server.delay = 0.05
        async let synced = session.sync()
        async let changed: Void = session.changePassphrase(current: "a passphrase for the session tests", new: "a brand new passphrase for the tests")
        _ = try await (synced, changed)
        fixture.server.delay = 0
        try await session.sync()
        let final = try currentBundleKeys(session)
        #expect(try keys(session) == final && final.dataKeyNext == nil)
        #expect(fixture.server.lock.withLock { fixture.server.records }.allSatisfy { opens($0, with: final.dataKey) })
    }
}
