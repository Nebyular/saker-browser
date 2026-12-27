import Foundation
import Testing
@testable import Saker

/// Two in-memory profiles syncing through a real Saker Sync Server. Runs only when one is given:
///
///     TEST_RUNNER_SAKER_SYNC_TEST_URL=https://127.0.0.1:18443 TEST_RUNNER_SAKER_SYNC_TEST_INVITE=XXXX-XXXX-XXXX-XXXX \
///       xcodebuild test … -only-testing:SakerTests/SyncIntegrationTests
///
/// The invite is used up. Keys stay in memory and the profiles live in a temporary folder: nothing touches the
/// Keychain or the real profile.
@MainActor
struct SyncIntegrationTests {
    nonisolated static let environment = ProcessInfo.processInfo.environment
    nonisolated static let enabled = environment["SAKER_SYNC_TEST_URL"] != nil && environment["SAKER_SYNC_TEST_INVITE"] != nil

    final class MemoryProfile: SyncLocalStore {
        var data: SyncLocalData
        init(name: String) {
            data = SyncLocalData(favourites: [], readingList: [], settings: BrowserSettings(), profileName: name, profileColour: "blue")
        }
        var syncData: SyncLocalData { data }
        func applySyncData(_ data: SyncLocalData) { self.data = data }
        func titles(in folder: String = "") -> [String] { data.favourites.filter { $0.folder == folder }.map(\.title) }
    }

    /// Every record of the session's space, as the server has it.
    private func everything(_ session: SyncSession) async throws -> [SyncAPI.Envelope] {
        let client = try #require(session.client), space = try #require(session.link?.space)
        var all: [SyncAPI.Envelope] = [], since: Int64 = 0
        while true {
            let page = try await client.records(since: since, space: space)
            all += page.records
            if !page.more { return all }
            since = page.cursor
        }
    }

    private func opens(_ envelope: SyncAPI.Envelope, with key: Data) -> Bool {
        guard let nonce = envelope.nonce, let ciphertext = envelope.ciphertext else { return false }
        return (try? SyncCrypto.open(.init(nonce: nonce, ciphertext: ciphertext), key: key,
                                     aad: SyncCrypto.recordAAD(space: envelope.space, collection: envelope.collection, id: envelope.id))) != nil
    }

    @Test(.enabled(if: SyncIntegrationTests.enabled), .timeLimit(.minutes(3)))
    func twoProfilesStayInStep() async throws {
        let url = try SyncServerAddress.parse(try #require(Self.environment["SAKER_SYNC_TEST_URL"]))
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-sync-test-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }

        // The server's certificate is self-signed: Saker shows its SPKI fingerprint and pins it once confirmed.
        let inspected = try await SyncClient.inspect(url)
        #expect(!inspected.trusted)
        #expect(inspected.certificate.spkiSHA256.count == 64)
        let server = SyncServerAddress(url: url, pin: inspected.certificate.spkiSHA256)
        // Without the pin, nothing is sent.
        await #expect(throws: SyncError.self) { try await SyncClient(server: SyncServerAddress(url: url, pin: nil)).info() }
        // With a wrong pin, the changed certificate is refused.
        do {
            _ = try await SyncClient(server: SyncServerAddress(url: url, pin: String(repeating: "0", count: 64))).info()
            Issue.record("A wrong pin was accepted")
        } catch SyncError.certificateChanged(let seen) {
            #expect(seen.spkiSHA256 == inspected.certificate.spkiSHA256)
        }

        let secrets = MemorySyncSecretStore()
        let username = "test-\(UUID().uuidString.prefix(8).lowercased())"
        let passphrase = "a long passphrase for the sync test"

        // Device A: a profile with favourites and a Reading List creates the account with the invite.
        let profileA = MemoryProfile(name: "Work")
        profileA.data.favourites = [BookmarkRecord(title: "WebKit", url: "https://webkit.org/", folder: ""),
                                    BookmarkRecord(title: "Swift", url: "https://swift.org/", folder: "Dev")]
        profileA.data.readingList = [ReadingListRecord(title: "Article", url: "https://news.example/article")]
        profileA.data.settings.homePage = "https://start.example/"
        let visitA = HistoryRecord(url: "https://a-visited.example/", title: "A visited", visited: Date().addingTimeInterval(-3600))
        profileA.data.history = [visitA]
        profileA.data.tabs = [SyncTabWindow(tabs: [SyncTab(title: "A's tab", url: "https://a-tab.example/", lastUsed: Date())])]
        profileA.data.addresses = [AddressCard(givenName: "Ada", familyName: "Lovelace", city: "London")]
        let onePassword = SyncExtension(kind: .firefox, id: "{d634138d-c276-4fc8-924b-40a0ea21d284}", name: "1Password", enabled: true)
        profileA.data.extensions = [onePassword]
        let a = SyncSession(file: folder.appendingPathComponent("a.json"), secretStore: secrets, secretAccount: "a", local: profileA)
        try await a.createAccount(server: server, username: username, invite: Self.environment["SAKER_SYNC_TEST_INVITE"]!,
                                  passphrase: passphrase, deviceName: "Test Mac A")
        #expect(a.isLinked && a.needsFirstSync)
        let planA = try await a.prepareFirstSync()
        #expect(planA.uploads[SyncEngine.favourites] == 2 && planA.uploads[SyncEngine.readingList] == 1)
        #expect(planA.uploads[SyncEngine.history] == 1 && planA.uploads[SyncEngine.addresses] == 1 && planA.uploads[SyncEngine.extensions] == 1)
        #expect(planA.downloads.isEmpty)
        try await a.commitFirstSync(planA)
        #expect(!a.needsFirstSync)

        // Device B: another profile that already has data signs in, finds the space by name, and merges.
        let profileB = MemoryProfile(name: "Personal")
        profileB.data.favourites = [BookmarkRecord(title: "WebKit (B)", url: "https://webkit.org/", folder: ""),
                                    BookmarkRecord(title: "Only on B", url: "https://b.example/", folder: "")]
        profileB.data.readingList = [ReadingListRecord(title: "B's read", url: "https://b.example/read")]
        profileB.data.history = [HistoryRecord(url: "https://b-visited.example/", title: "B visited", visited: Date().addingTimeInterval(-1800))]
        profileB.data.tabs = [SyncTabWindow(tabs: [SyncTab(title: "B's tab", url: "https://b-tab.example/", lastUsed: Date())])]
        profileB.data.addresses = []
        profileB.data.extensions = []
        let b = SyncSession(file: folder.appendingPathComponent("b.json"), secretStore: secrets, secretAccount: "b", local: profileB)
        await #expect(throws: SyncError.wrongPassphrase) {
            try await b.signIn(server: server, username: username, passphrase: "not the passphrase at all", deviceName: "Test Mac B")
        }
        try await b.signIn(server: server, username: username, passphrase: passphrase, deviceName: "Test Mac B")
        let spaces = try await b.spaces()
        #expect(spaces.map(\.name) == ["Work"])
        try b.linkExistingSpace(try #require(spaces.first).id)
        let planB = try await b.prepareFirstSync()
        #expect(planB.uploads[SyncEngine.favourites] == 1)
        #expect(planB.uploads[SyncEngine.readingList] == 1)
        #expect(planB.downloads[SyncEngine.favourites] == 2)
        #expect(planB.uploads[SyncEngine.history] == 1 && planB.downloads[SyncEngine.history] == 1)
        #expect(planB.downloads[SyncEngine.addresses] == 1 && planB.downloads[SyncEngine.extensions] == nil)
        try await b.commitFirstSync(planB)
        try await a.sync()
        #expect(Set(profileA.data.favourites.map(\.title)) == ["WebKit", "Swift", "Only on B"])
        #expect(Set(profileB.data.favourites.map(\.title)) == Set(profileA.data.favourites.map(\.title)))
        #expect(Set(profileA.data.readingList.map(\.url)) == Set(profileB.data.readingList.map(\.url)))
        #expect(profileB.data.profileName == "Work")
        #expect(profileB.data.settings.homePage == "https://start.example/")

        // History, open tabs, addresses and the extension list (spec 5.6, 5.7, 5.9, 5.10).
        #expect(profileA.data.history.map(\.url) == ["https://a-visited.example/", "https://b-visited.example/"])
        #expect(profileB.data.history.map(\.url) == profileA.data.history.map(\.url))
        #expect(b.otherDevices.map(\.name) == ["Test Mac A"])
        #expect(b.otherDevices.first?.windows.first?.map(\.url) == ["https://a-tab.example/"])
        #expect(a.otherDevices.map(\.name) == ["Test Mac B"])
        #expect(profileB.data.addresses?.map(\.givenName) == ["Ada"])
        #expect(b.extensionSuggestions.map(\.name) == ["1Password"] && a.extensionSuggestions.isEmpty)
        #expect(profileB.data.extensions == [])

        // A deletes its visit; B clears what is left; A removes the extension.
        profileA.data.history.removeAll { $0.id == visitA.id }
        a.historyDeleted([visitA.id])
        profileA.data.extensions = []
        a.captureLocalChanges()
        try await a.sync()
        try await b.sync()
        #expect(profileB.data.history.map(\.url) == ["https://b-visited.example/"])
        #expect(b.extensionSuggestions.isEmpty)
        profileB.data.history = []
        b.historyCleared(after: Date(timeIntervalSince1970: 0), before: Date())
        profileB.data.addresses?[0].city = "Marylebone"
        b.captureLocalChanges()
        try await b.sync()
        profileA.data.history.append(HistoryRecord(url: "https://after-clear.example/", title: "Later", visited: Date().addingTimeInterval(120)))
        try await a.sync()
        try await b.sync()
        #expect(profileA.data.history.map(\.url) == ["https://after-clear.example/"])
        #expect(profileB.data.history.map(\.url) == ["https://after-clear.example/"])
        #expect(profileA.data.addresses?.first?.city == "Marylebone")

        // Change notifications: B listens while A writes.
        let events = try await (try #require(b.client)).events()
        let listener = Task { () -> Int64? in
            for try await cursor in events { return cursor }
            return nil
        }
        try await Task.sleep(for: .milliseconds(300))

        // A deletion on A reaches B.
        profileA.data.favourites.removeAll { $0.title == "Only on B" }
        a.captureLocalChanges()
        try await a.sync()
        let notified = try await listener.value
        #expect(notified != nil)
        try await b.sync()
        #expect(!profileB.data.favourites.contains { $0.title == "Only on B" })

        // A conflict: B changes the article's title first, A later; B syncs last, A's newer change still wins.
        profileB.data.readingList[try #require(profileB.data.readingList.firstIndex { $0.url.contains("article") })].title = "B's title"
        b.captureLocalChanges()
        try await Task.sleep(for: .milliseconds(20))
        profileA.data.readingList[try #require(profileA.data.readingList.firstIndex { $0.url.contains("article") })].title = "A's title"
        a.captureLocalChanges()
        try await a.sync()
        try await b.sync()
        try await a.sync()
        #expect(profileA.data.readingList.first { $0.url.contains("article") }?.title == "A's title")
        #expect(profileB.data.readingList.first { $0.url.contains("article") }?.title == "A's title")

        // Order: B moves a favourite; A sees the same order.
        let topB = profileB.data.favourites.filter { $0.folder == "" }
        #expect(topB.count == 1)
        profileB.data.favourites.append(BookmarkRecord(title: "Second", url: "https://second.example/", folder: ""))
        profileB.data.favourites.append(BookmarkRecord(title: "Third", url: "https://third.example/", folder: ""))
        b.captureLocalChanges()
        try await b.sync()
        let third = try #require(profileB.data.favourites.firstIndex { $0.title == "Third" })
        let moved = profileB.data.favourites.remove(at: third)
        profileB.data.favourites.insert(moved, at: 0)
        b.captureLocalChanges()
        try await b.sync()
        try await a.sync()
        #expect(profileA.titles() == profileB.titles())
        #expect(profileA.titles().first == "Third")

        // A server can't delete by itself (spec 5.1): it refuses a deletion without a tombstone, and B ignores one whose
        // tombstone isn't sealed with the space's key.
        let clientA = try #require(a.client), space = try #require(a.link?.space)
        let target = try #require(profileA.data.favourites.first { $0.title == "Third" }).id.uuidString.lowercased()
        await #expect(throws: SyncError.self) {
            _ = try await clientA.post([SyncAPI.Envelope(space: space, collection: SyncEngine.favourites, id: target, nonce: nil,
                                                         ciphertext: nil, deleted: true)], bundleRevision: try #require(a.link).bundleRevision)
        }
        let forged = try SyncCrypto.seal(SyncEngine.tombstone("9999999999999-0000-server").canonicalData, key: SyncCrypto.random(32),
                                         aad: SyncCrypto.recordAAD(space: space, collection: SyncEngine.favourites, id: target))
        _ = try await clientA.post([SyncAPI.Envelope(space: space, collection: SyncEngine.favourites, id: target, nonce: forged.nonce,
                                                     ciphertext: forged.ciphertext, deleted: true)], bundleRevision: try #require(a.link).bundleRevision)
        try await b.sync()
        #expect(profileB.titles().contains("Third") && b.lastSkipped == 1)
        // A real deletion of Third would apply; instead A renames it, which puts it back on the server.
        profileA.data.favourites[try #require(profileA.data.favourites.firstIndex { $0.title == "Third" })].title = "Third again"
        a.captureLocalChanges()
        try await a.sync()
        try await b.sync()
        #expect(profileB.titles().contains("Third again") && b.lastSkipped == 0)

        // A third device signs in and is removed from A: the data keys rotate (spec 3.5). Every record on the server,
        // deletions included, opens with the new key only; C is signed out; B picks the new keys up.
        let profileC = MemoryProfile(name: "Third")
        let c = SyncSession(file: folder.appendingPathComponent("c.json"), secretStore: secrets, secretAccount: "c", local: profileC)
        try await c.signIn(server: server, username: username, passphrase: passphrase, deviceName: "Test Mac C")
        let oldKeys = try #require(a.engine).keys, revisionBefore = try #require(a.link).bundleRevision
        try await a.removeDevice(try #require(c.link).deviceID)
        let rotated = try #require(a.engine).keys
        #expect(rotated.dataKey != oldKeys.dataKey && rotated.dataKeyNext == nil && rotated.idKey != oldKeys.idKey)
        #expect(a.link?.bundleRevision == revisionBefore + 2 && a.link?.rotationPending == nil)
        await #expect(throws: SyncError.signedOut) { _ = try await c.spaces() }
        let afterRotation = try await everything(a)
        #expect(afterRotation.contains { $0.deleted } && afterRotation.contains { $0.collection == SyncEngine.history })
        #expect(afterRotation.allSatisfy { opens($0, with: rotated.dataKey) && !opens($0, with: oldKeys.dataKey) })
        // A batch sealed with the old bundle's keys is refused by the server.
        let stale = try SyncCrypto.seal(Data("{}".utf8), key: oldKeys.dataKey, aad: SyncCrypto.recordAAD(space: space, collection: SyncEngine.favourites, id: target))
        await #expect(throws: SyncError.staleBundle) {
            _ = try await (try #require(b.client)).post([SyncAPI.Envelope(space: space, collection: SyncEngine.favourites, id: target,
                                                                          nonce: stale.nonce, ciphertext: stale.ciphertext, deleted: false)],
                                                        bundleRevision: revisionBefore)
        }
        profileB.data.favourites.append(BookmarkRecord(title: "After rotation", url: "https://rotated.example/", folder: ""))
        b.captureLocalChanges()
        try await b.sync()
        #expect(try #require(b.engine).keys.dataKey == rotated.dataKey)
        try await a.sync()
        #expect(profileA.titles().contains("After rotation") && a.lastSkipped == 0 && b.lastSkipped == 0)
        #expect(try await everything(a).allSatisfy { opens($0, with: rotated.dataKey) })

        // A rotation left under way, then another removal: the pending key (which a removed device may have seen) is
        // given up for a fresh one, and nothing stays sealed with it.
        try await a.beginRotation()
        let givenUpKeys = try #require(a.engine).keys
        let givenUp = try #require(givenUpKeys.dataKeyNext)
        let profileD = MemoryProfile(name: "Fourth")
        let d = SyncSession(file: folder.appendingPathComponent("d.json"), secretStore: secrets, secretAccount: "d", local: profileD)
        try await d.signIn(server: server, username: username, passphrase: passphrase, deviceName: "Test Mac D")
        try await a.removeDevice(try #require(d.link).deviceID)
        let rotatedAgain = try #require(a.engine).keys
        #expect(rotatedAgain.dataKey != givenUp && rotatedAgain.dataKey != rotated.dataKey && rotatedAgain.dataKeyNext == nil)
        #expect(try await everything(a).allSatisfy { opens($0, with: rotatedAgain.dataKey) && !opens($0, with: givenUp) })
        try await b.sync()
        #expect(try #require(b.engine).keys.dataKey == rotatedAgain.dataKey && b.lastSkipped == 0)

        // A rotation left under way when the passphrase changes is given up too: its key was wrapped with the old
        // passphrase's masterKey.
        try await a.beginRotation()
        let pendingAtChangeKeys = try #require(a.engine).keys
        let pendingAtChange = try #require(pendingAtChangeKeys.dataKeyNext)

        // Devices, then a passphrase change on A: B is signed out and signs in again with the new passphrase.
        let devices = try await a.devices()
        #expect(devices.count == 2 && devices.filter(\.current).count == 1)
        let newPassphrase = "an even longer passphrase for the test"
        await #expect(throws: SyncError.wrongPassphrase) { try await a.changePassphrase(current: "wrong wrong wrong", new: newPassphrase) }
        try await a.changePassphrase(current: passphrase, new: newPassphrase)
        // The passphrase change rotated the data keys too.
        let afterChange = try #require(a.engine).keys
        #expect(afterChange.dataKey != rotatedAgain.dataKey && afterChange.dataKey != pendingAtChange && afterChange.dataKeyNext == nil)
        #expect(try await everything(a).allSatisfy {
            opens($0, with: afterChange.dataKey) && !opens($0, with: rotatedAgain.dataKey) && !opens($0, with: pendingAtChange)
        })
        await #expect(throws: SyncError.signedOut) { try await b.sync() }
        b.forgetToken()
        // The account's salt is new: refused until the user says they changed the passphrase.
        await #expect(throws: SyncError.passphraseChanged) {
            try await b.signIn(server: server, username: username, passphrase: newPassphrase, deviceName: "Test Mac B")
        }
        try await b.signIn(server: server, username: username, passphrase: newPassphrase, deviceName: "Test Mac B", passphraseChanged: true)
        #expect(b.isLinked && !b.needsFirstSync)
        #expect(try #require(b.engine).keys.dataKey == afterChange.dataKey)
        profileB.data.settings.showFavouritesBar = true
        b.captureLocalChanges()
        try await b.sync()
        try await a.sync()
        #expect(profileA.data.settings.showFavouritesBar)

        // A restart: a fresh session reads the same file and keeps syncing from where it was.
        let reloaded = SyncSession(file: folder.appendingPathComponent("a.json"), secretStore: secrets, secretAccount: "a", local: profileA)
        #expect(reloaded.link == a.link)
        try reloaded.loadSecrets()
        #expect(reloaded.state?.cursor == a.state?.cursor && reloaded.state?.clock == a.state?.clock && !reloaded.needsFirstSync)
        profileA.data.favourites.append(BookmarkRecord(title: "After restart", url: "https://restart.example/", folder: ""))
        reloaded.captureLocalChanges()
        try await reloaded.sync()
        try await b.sync()
        #expect(profileB.data.favourites.contains { $0.title == "After restart" })
        // B signed in again as a new device: its old tabs record went, so A sees it once.
        try await reloaded.sync()
        #expect(reloaded.otherDevices.map(\.name) == ["Test Mac B"])
        #expect(profileA.data.addresses?.first?.city == "Marylebone")

        // Turning sync off forgets the link and keys, keeps the data, and signs the device out.
        let kept = profileA.data
        await a.turnOff()
        #expect(a.link == nil)
        #expect(try secrets.load("a") == nil)
        #expect(profileA.data == kept)
        #expect(!FileManager.default.fileExists(atPath: folder.appendingPathComponent("a.json").path))
        let remaining = try await b.devices()
        #expect(!remaining.contains { $0.name == "Test Mac A" })
        // A's open tabs left with it.
        try await b.sync()
        #expect(b.otherDevices.isEmpty)
        await b.turnOff()
    }

    // MARK: Moving an account (version 2, section 9)

    /// "make" against Saker Sync Server 0.1.0, then "move" against 0.1.1 on the same data folder.
    nonisolated static let movePhase = environment["SAKER_SYNC_TEST_MOVE"]

    private final class TrustAll: NSObject, URLSessionDelegate {
        func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge) async -> (URLSession.AuthChallengeDisposition, URLCredential?) {
            (.useCredential, challenge.protectionSpace.serverTrust.map(URLCredential.init(trust:)))
        }
    }

    @Test(.enabled(if: SyncIntegrationTests.enabled && SyncIntegrationTests.movePhase != nil), .timeLimit(.minutes(3)))
    func anAccountFrom010Moves() async throws {
        let passphrase = "a passphrase that moves with its account"
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-sync-move", isDirectory: true)
        let file = folder.appendingPathComponent("sync.json"), secretsFile = folder.appendingPathComponent("secrets.json")
        let url = try SyncServerAddress.parse(try #require(Self.environment["SAKER_SYNC_TEST_URL"]))
        let profile = MemoryProfile(name: "Moved")
        let secrets = MemorySyncSecretStore()
        let ids = (0..<4).map { UUID(uuidString: "00000000-0000-4000-8000-00000000000\($0)")! }
        profile.data.favourites = [BookmarkRecord(id: ids[0], title: "WebKit", url: "https://webkit.org/", folder: "")]
        profile.data.readingList = [ReadingListRecord(id: ids[1], title: "Read", url: "https://read.example/", added: Date(timeIntervalSince1970: 1_798_000_000))]
        profile.data.history = [HistoryRecord(id: ids[2], url: "https://visited.example/", title: "Visited", visited: Date(timeIntervalSince1970: 1_798_300_000))]

        if Self.movePhase == "make" {
            try? FileManager.default.removeItem(at: folder)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            let pin = try await SyncClient.inspect(url).certificate.spkiSHA256
            let salt = SyncCrypto.random(16), dataKey = SyncCrypto.random(32), idKey = SyncCrypto.random(32), space = UUID().uuidString.lowercased()
            let keys = try SyncCrypto.deriveKeys(passphrase: passphrase, salt: salt, memoryKiB: 65536, iterations: 3)
            let entry = JSONValue.object(["dataKey": .string(dataKey.base64EncodedString()), "idKey": .string(idKey.base64EncodedString())])
            var bundle = try SyncBundle(plaintext: JSONValue.object(["v": .int(1), "spaces": .object([space: entry])]).canonicalData)
            let sealed = try bundle.seal(masterKey: keys.masterKey, revision: 1)
            var request = URLRequest(url: url.appendingPathComponent("v1/accounts"))
            request.httpMethod = "POST"
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try JSONSerialization.data(withJSONObject: [
                "username": "mover", "invite": try #require(Self.environment["SAKER_SYNC_TEST_INVITE"]), "authKey": keys.authKey.base64EncodedString(),
                "kdf": ["salt": salt.base64EncodedString(), "memory": 65536, "iterations": 3],
                "bundle": ["nonce": sealed.nonce.base64EncodedString(), "ciphertext": sealed.ciphertext.base64EncodedString()],
                "deviceName": "Old Mac", "platform": "macos"])
            let (data, response) = try await URLSession(configuration: .ephemeral, delegate: TrustAll(), delegateQueue: nil).data(for: request)
            #expect((response as? HTTPURLResponse)?.statusCode == 201, "\(String(decoding: data, as: UTF8.self))")
            struct Made: Decodable { var device: String; var token: String }
            let made = try JSONDecoder().decode(Made.self, from: data)
            struct Saved: Encodable { var link: SyncLink; var state: SyncSpaceState }
            var state = SyncSpaceState(device: made.device)
            (state.merged, state.joined) = (true, 1)
            let link = SyncLink(server: .init(url: url, pin: pin), username: "mover", deviceID: made.device, deviceName: "Old Mac", bundleRevision: 1, space: space, salt: salt)
            try SyncSession.encoder.encode(Saved(link: link, state: state)).write(to: file)
            try secrets.save(SyncSecrets(token: made.token, masterKey: keys.masterKey, bundle: bundle.plaintext), "move")
            let session = SyncSession(file: file, secretStore: secrets, secretAccount: "move", local: profile)
            try session.loadSecrets()
            #expect(try await session.sync().sent > 0)
            #expect(session.link?.accountVersion == 1)
            try JSONEncoder().encode(try #require(try secrets.load("move"))).write(to: secretsFile)
            // The state file is written in the background.
            session.save()
            try await Task.sleep(for: .seconds(1))
            return
        }

        defer { try? FileManager.default.removeItem(at: folder) }
        try secrets.save(try JSONDecoder().decode(SyncSecrets.self, from: Data(contentsOf: secretsFile)), "move")
        let session = SyncSession(file: file, secretStore: secrets, secretAccount: "move", local: profile)
        try session.loadSecrets()
        #expect(session.link?.accountVersion == 1)
        try await session.sync()
        await #expect(throws: SyncError.passphraseMismatch) { try await session.upgradeAccount(passphrase: "not that passphrase at all") }
        try await session.upgradeAccount(passphrase: passphrase)
        #expect(session.link?.accountVersion == 2 && !session.isRotating)
        let keys = try #require(session.engine?.keys)
        let records = try await everything(session)
        #expect(records.count > 10 && records.allSatisfy { opens($0, with: keys.dataKey) })

        // Another device signs in with version 2 and has it all.
        let other = MemoryProfile(name: "PC")
        let second = SyncSession(file: folder.appendingPathComponent("second.json"), secretStore: MemorySyncSecretStore(), secretAccount: "second", local: other)
        try await second.signIn(server: try #require(session.link?.server), username: "mover", passphrase: passphrase, deviceName: "PC")
        try second.linkExistingSpace(try #require(session.link?.space))
        try await second.commitFirstSync(try await second.prepareFirstSync())
        #expect(other.data.favourites.map(\.title) == ["WebKit"] && other.data.readingList.map(\.title) == ["Read"])
        #expect(other.data.history.map(\.url) == ["https://visited.example/"])
    }
}
