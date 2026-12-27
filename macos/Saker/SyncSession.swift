import Foundation

/// Where a profile's synced data lives on this device: the app's ProfileStore, or memory in tests.
@MainActor protocol SyncLocalStore: AnyObject {
    var syncData: SyncLocalData { get }
    func applySyncData(_ data: SyncLocalData)
    /// Writes what changed to disk. False if that failed; the sync state isn't saved then, so it is never ahead of the data.
    func saveNow() -> Bool
    /// Just the extension list, for suggestions, without reading anything else (the address book, say).
    var syncExtensions: [SyncExtension]? { get }
}

extension SyncLocalStore {
    var syncExtensions: [SyncExtension]? { syncData.extensions }
    func saveNow() -> Bool { true }
}

/// A profile's link to an account and a space. Kept with the sync state in the profile folder (`sync.json`); the
/// token and keys are in the Keychain (spec 8).
struct SyncLink: Codable, Equatable, Sendable {
    var server: SyncServerAddress
    var username: String
    var deviceID: String
    var deviceName: String
    var bundleRevision: Int64 = 0
    /// Nil until the user picks a space for this profile.
    var space: String?
    /// A device was removed and the data keys haven't been rotated yet (spec 3.5); the next sync does it.
    var rotationPending: Bool?
    /// The salt the passphrase was last hashed with (not a secret). A server that gives another one either had a
    /// passphrase change or is passing on another server's. Nil in links from before it was kept.
    var salt: Data?
    /// The account's version of the protocol; nil in links from before version 2. Once 2, version 1 is never used again.
    var version: Int?

    var accountVersion: Int { version ?? 1 }

    /// "Install extensions from my other devices"; nil until the user changes it, which means on. Not synced.
    var installsExtensions: Bool?
}

/// What a first sync will do (spec 6.3), shown before anything is sent.
struct SyncFirstSyncPlan: Equatable, Sendable {
    var envelopes: [SyncAPI.Envelope]
    var cursor: Int64
    /// New items this device adds to the space, by collection.
    var uploads: [String: Int]
    /// Items the space adds to this device, by collection.
    var downloads: [String: Int]
    var skipped: Int
    /// Local history visits the space's deletions and `history-clear` commands remove (spec 5.6).
    var removedVisits = 0
    /// Local history visits older than the space's `privacy.historyRetentionDays`, which this profile then drops.
    var prunedVisits = 0
    /// The space's retention, when it differs from this profile's.
    var retentionDays: Int?
    /// Add-ons from addons.mozilla.org that will be installed here by themselves (spec 5.10); nil when this Mac's own
    /// aren't known yet, so the user is asked later.
    var addOns: [String]? = []
}

struct SyncSpaceSummary: Identifiable, Equatable, Sendable {
    var id: String
    var name: String
    var colour: String?
    /// Linked to another profile on this Mac (spec 4: two profiles never share a space on one device).
    var linkedElsewhere: Bool
}

/// One profile's sync with one account and space: sign-in, keys, first sync, and each sync after. Runs on the main
/// actor; only the network and Argon2 wait elsewhere.
///
/// Every `await` is a point where Turn Off or a new sign-in may have happened. `generation` changes with each of
/// them, and nothing read before an `await` is written back after it unless the generation is unchanged; values are
/// then changed in place, never restored from copies.
@MainActor final class SyncSession {
    let file: URL?
    let secretStore: any SyncSecretStore
    let secretAccount: String
    let local: any SyncLocalStore
    /// Other profiles' spaces on this device, which this one may not use.
    var spacesLinkedElsewhere: () -> Set<String> = { [] }

    private(set) var link: SyncLink?
    private(set) var engine: SyncEngine?
    private var secrets: SyncSecrets?
    private(set) var limits = SyncAPI.Info.Limits()
    private(set) var lastSkipped = 0
    /// Records waiting to be sent that are larger than the server accepts.
    private(set) var tooLarge = 0
    /// Records kept but not shown here, because this profile has as many as sync adds (`SyncEngine.maxItems`).
    private(set) var overLimit = 0
    private(set) var generation = 0
    private var cachedClient: SyncClient?

    init(file: URL?, secretStore: any SyncSecretStore, secretAccount: String, local: any SyncLocalStore) {
        self.file = file
        self.secretStore = secretStore
        self.secretAccount = secretAccount
        self.local = local
        Self.waitForSaves()
        if let file, let data = try? Data(contentsOf: file) {
            if let saved = try? Self.decoder.decode(SavedFile.self, from: data) {
                link = saved.link
                pendingState = saved.state
            } else {
                syncLog.error("The sync state file was unreadable and was set aside")
                try? FileManager.default.moveItem(at: file, to: file.deletingPathExtension()
                    .appendingPathExtension("damaged-\(Int(Date().timeIntervalSince1970)).json"))
            }
        }
    }

    private struct SavedFile: Codable, Sendable {
        var link: SyncLink
        var state: SyncSpaceState?
    }

    nonisolated static var encoder: JSONEncoder {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        return encoder
    }

    nonisolated static var decoder: JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return decoder
    }

    /// State read from disk, waiting for the keys.
    private var pendingState: SyncSpaceState?

    var isLinked: Bool { link?.space != nil }
    var hasToken: Bool { secrets?.token != nil }
    var state: SyncSpaceState? { engine?.state ?? pendingState }

    /// One client (and URL session) for as long as the server, pin and token stay the same.
    var client: SyncClient? {
        guard let link else { return nil }
        if let cachedClient, cachedClient.server == link.server, cachedClient.token == secrets?.token,
           cachedClient.version == link.accountVersion { return cachedClient }
        let client = SyncClient(server: link.server, token: secrets?.token, version: link.accountVersion)
        cachedClient = client
        return client
    }

    /// Throws if Turn Off or another sign-in happened while waiting.
    private func check(_ generation: Int) throws {
        guard generation == self.generation, !Task.isCancelled else { throw SyncError.cancelled }
    }

    // MARK: Keys

    /// Reads the token and keys from the store, once. Only called when sync is used.
    func loadSecrets() throws {
        guard secrets == nil, link != nil else { return }
        secrets = try secretStore.load(secretAccount)
        try prepareEngine()
    }

    private func prepareEngine() throws {
        guard let link, let space = link.space, secrets != nil else { return }
        if link.accountVersion == 2, secrets?.localKey == nil {
            secrets?.localKey = SyncCrypto.random(32)
            try storeSecrets()
        }
        guard let secrets else { return }
        let bundle = try SyncBundle(plaintext: secrets.bundle)
        guard var keys = bundle.spaces[space] else { throw SessionError.spaceGone }
        keys.deviceKey = secrets.localKey
        let old = secrets.oldIDKeys ?? []
        if engine == nil {
            var prepared = SyncEngine(space: space, keys: keys, state: pendingState ?? SyncSpaceState(device: link.deviceID))
            prepared.openDiskState(oldIDKeys: old)
            engine = prepared
            pendingState = nil
        }
        // What is saved by record id moves to the ids of the bundle's id key (version 2, section 3.5, step 4).
        engine?.adopt(keys, oldIDKeys: old)
        engine?.deviceName = link.deviceName
    }

    private func storeSecrets() throws {
        guard let secrets else { return }
        try secretStore.save(secrets, secretAccount)
    }

    /// Writes the state file. With a large history it is megabytes, so it is encoded and written off the main actor,
    /// in order, on one queue; removing it (Turn Off) waits for the writes before it.
    func save() {
        guard let file else { return }
        guard let link else {
            Self.writer.sync { try? FileManager.default.removeItem(at: file) }
            return
        }
        // State ahead of the data would make what a crash lost look like deletions and old values like new ones.
        guard local.saveNow() else {
            syncLog.error("The sync state wasn't saved: the profile couldn't be")
            return
        }
        appliedUnsaved = false
        let saved = SavedFile(link: link, state: engine?.diskState() ?? pendingState)
        Self.writer.async {
            do {
                try Self.encoder.encode(saved).write(to: file, options: .atomic)
            } catch {
                syncLog.error("Saving the sync state failed: \(error.localizedDescription, privacy: .public)")
            }
        }
    }

    /// Received changes are in the profile, but the state that says so isn't saved: after a crash they would look like
    /// changes made here.
    private var appliedUnsaved = false

    /// Before the profile is saved on its own.
    func saveIfApplied() { if appliedUnsaved { save() } }

    /// Favourites, the Reading List or settings were lost here (a damaged or missing file). Nothing may be sent as deleted
    /// for that: the profile goes through the first sync again, which only adds.
    func startAgain(damaged: Set<String>, missing: Set<String>) -> Bool {
        guard let state, state.merged == true else { return false }
        let gone = state.records.values.contains { missing.contains($0.collection) && !$0.deleted && !$0.held }
        guard gone || !damaged.isEmpty else { return false }
        let fresh = SyncSpaceState(device: state.clock.device)
        if engine != nil { engine?.state = fresh } else { pendingState = fresh }
        save()
        return true
    }

    nonisolated private static let writer = DispatchQueue(label: "Saker Sync state", qos: .utility)

    /// Returns once every state file write asked for so far is done.
    nonisolated static func waitForSaves() { writer.sync {} }

    enum SessionError: Error, LocalizedError, Equatable {
        case notSignedIn, spaceGone, weakPassphrase, registrationClosed, spaceInUse

        var errorDescription: String? {
            switch self {
            case .notSignedIn: "This profile isn't signed in to Saker Sync."
            case .spaceGone: "This profile's space was deleted from the account. Turn off sync, then set it up again."
            case .weakPassphrase: "Use a passphrase of at least \(SyncCrypto.minimumPassphraseLength) characters."
            case .registrationClosed: "This server isn't accepting new accounts."
            case .spaceInUse: "Another profile on this Mac already uses that space."
            }
        }
    }

    private static func derive(_ username: String, _ passphrase: String, _ kdf: SyncAPI.KDF) async throws -> SyncCrypto.Keys2 {
        // Parameters weaker than the defaults, or a salt that isn't 16 bytes, are refused before any guessing helps (3.1).
        guard SyncCrypto.acceptable(memoryKiB: kdf.memory, iterations: kdf.iterations, salt: kdf.salt) else {
            throw SyncCrypto.CryptoError.unsupportedParameters
        }
        return try await Task.detached(priority: .userInitiated) {
            try SyncCrypto.deriveKeys2(username: username, passphrase: passphrase, salt: kdf.salt, memoryKiB: kdf.memory, iterations: kdf.iterations)
        }.value
    }

    private static func newKDF() -> SyncAPI.KDF {
        .init(salt: SyncCrypto.random(SyncCrypto.saltBytes), memory: SyncCrypto.defaultMemoryKiB, iterations: SyncCrypto.defaultIterations)
    }

    // MARK: Account

    /// Creates an account with an invite, with a first space for this profile, and signs this device in. The server is
    /// told `serverName` (it can read it); `deviceName` is only in the encrypted tabs record.
    func createAccount(server: SyncServerAddress, username: String, invite: String?, passphrase: String,
                       deviceName: String, serverName: String? = nil) async throws {
        guard passphrase.precomposedStringWithCanonicalMapping.count >= SyncCrypto.minimumPassphraseLength else {
            throw SessionError.weakPassphrase
        }
        let start = generation
        let client = SyncClient(server: server)
        let info = try await client.info()
        if info.registration == "closed" { throw SessionError.registrationClosed }
        let kdf = Self.newKDF()
        let keys = try await Self.derive(username, passphrase, kdf)
        var bundle = SyncBundle()
        let space = bundle.addSpace()
        // The server stores the first bundle as revision 1, which is also written inside it.
        var wrapped = try bundle.seal(masterKey: keys.masterKey, revision: 1)
        wrapped.revision = nil
        let session = try await client.createAccount(username: username, invite: invite?.isEmpty == false ? invite : nil, keys: keys, kdf: kdf,
                                                     bundle: wrapped, deviceName: serverName ?? deviceName)
        try check(start)
        generation += 1
        limits = info.limits
        engine = nil
        pendingState = nil
        link = SyncLink(server: server, username: username, deviceID: session.device, deviceName: deviceName, bundleRevision: 1,
                        salt: kdf.salt, version: 2)
        secrets = SyncSecrets(token: session.token, masterKey: keys.masterKey, bundle: bundle.plaintext)
        try storeSecrets()
        try use(space: space)
    }

    /// Signs this device in with the passphrase. Also used after being signed out: the link and space are kept, and a
    /// salt other than the last one is refused before anything made from the passphrase is sent, unless the user says
    /// the passphrase was changed.
    /// `mayMove`: when the account turns out to be on version 1 still, it is moved.
    func signIn(server: SyncServerAddress, username: String, passphrase: String, deviceName: String,
                serverName: String? = nil, passphraseChanged: Bool = false, mayMove: Bool = true) async throws {
        let start = generation
        let client = SyncClient(server: server)
        let info = try await client.info()
        let sameAccount = link?.server.url == server.url && link?.username.lowercased() == username.lowercased()
        let wasVersion1 = sameAccount && link?.accountVersion == 1
        var derived: SyncCrypto.Keys2?, usedSalt: Data?
        let session: SyncAPI.Session
        do {
            session = try await client.signIn(username: username, deviceName: serverName ?? deviceName) { kdf in
                if sameAccount, !wasVersion1, !passphraseChanged, let salt = self.link?.salt, salt != kdf.salt { throw SyncError.passphraseChanged }
                if let derived, usedSalt == kdf.salt { return derived }
                let keys = try await Self.derive(username, passphrase, kdf)
                // Turned off while the passphrase was hashed: nothing made from it is sent.
                try self.check(start)
                (derived, usedSalt) = (keys, kdf.salt)
                return keys
            }
        } catch SyncError.signedOut {
            // The account may not have been moved to version 2 yet; this Mac, linked to it before, can do that.
            if wasVersion1, mayMove {
                try check(start)
                return try await upgradeAccount(passphrase: passphrase)
            }
            throw SyncError.wrongPassphrase
        }
        guard let keys = derived else { throw SyncError.badResponse }
        let wrapped = try await client.with(token: session.token).bundle()
        try check(start)
        // Signing in again to the same account: a bundle older than the one this device saw is refused (3.2).
        if sameAccount, let known = link?.bundleRevision, (wrapped.revision ?? 0) < known { throw SyncError.bundleRollback }
        let bundle = try SyncBundle.open(wrapped, masterKey: keys.masterKey, version: 2)
        generation += 1
        limits = info.limits
        let keepSpace = sameAccount ? link?.space : nil
        if keepSpace == nil { engine = nil; pendingState = nil }
        link = SyncLink(server: server, username: username, deviceID: session.device, deviceName: deviceName,
                        bundleRevision: wrapped.revision ?? 0, space: keepSpace, rotationPending: sameAccount ? link?.rotationPending : nil,
                        salt: usedSalt, version: 2, installsExtensions: sameAccount ? link?.installsExtensions : nil)
        let old = keepSpace == nil ? nil : secrets
        secrets = SyncSecrets(token: session.token, masterKey: keys.masterKey, bundle: bundle.plaintext, localKey: old?.localKey,
                              oldIDKeys: old.map { Self.oldIDKeys($0, space: keepSpace, now: bundle) })
        try storeSecrets()
        if keepSpace != nil {
            engine?.state.clock.device = session.device
            pendingState?.clock.device = session.device
            try prepareEngine()
        }
        save()
    }

    /// The space's earlier id keys, with the one in use so far if `now` brings another.
    private static func oldIDKeys(_ secrets: SyncSecrets, space: String?, now: SyncBundle) -> [Data] {
        let known = secrets.oldIDKeys ?? []
        guard let space, let before = (try? SyncBundle(plaintext: secrets.bundle))?.spaces[space]?.currentIDKey,
              before != now.spaces[space]?.currentIDKey, !known.contains(before) else { return known }
        return Array(([before] + known).prefix(8))
    }

    /// Moves a version 1 account to version 2 (section 9), then finishes the key rotation that starts. Nothing made from the
    /// passphrase is sent unless it gives the `masterKey` this Mac already has.
    func upgradeAccount(passphrase: String) async throws {
        try await exclusive {
            do { try await performUpgrade(passphrase) } catch SyncError.wrongVersion {
                // It has moved already: from another device, or from here without the answer arriving.
                guard let link else { throw SessionError.notSignedIn }
                try await signIn(server: link.server, username: link.username, passphrase: passphrase, deviceName: link.deviceName,
                                 serverName: SyncManager.serverDeviceName, mayMove: false)
            }
        }
    }

    /// The server says the account is on version 2 now: this Mac has to sign in again, and never uses version 1 again (section 9).
    func accountMoved() {
        guard link?.accountVersion == 1 else { return }
        link?.version = 2
        // Moving gave the account a new salt and new keys.
        link?.salt = nil
        link?.rotationPending = nil
        forgetToken()
        save()
    }

    private func performUpgrade(_ passphrase: String) async throws {
        guard let link, link.accountVersion == 1, let known = secrets?.masterKey else { throw SessionError.notSignedIn }
        guard link.space == nil || state?.merged == true else { throw SyncError.needsUpgrade }
        let start = generation
        _ = try await SyncClient(server: link.server).info()
        // What others changed is known before the keys change.
        if hasToken, link.space != nil { try await performSync() }
        var old = SyncClient(server: link.server, token: secrets?.token, version: 1)
        let kdf = try await old.prelogin(username: link.username).kdf
        guard SyncCrypto.acceptable(memoryKiB: kdf.memory, iterations: kdf.iterations, salt: kdf.salt) else {
            throw SyncCrypto.CryptoError.unsupportedParameters
        }
        let keys = try await Task.detached(priority: .userInitiated) {
            try SyncCrypto.deriveKeys(passphrase: passphrase, salt: kdf.salt, memoryKiB: kdf.memory, iterations: kdf.iterations)
        }.value
        guard keys.masterKey == known else { throw SyncError.passphraseMismatch }
        let kdf2 = Self.newKDF()
        let keys2 = try await Self.derive(link.username, passphrase, kdf2)
        try check(start)
        var token = secrets?.token, device = link.deviceID
        if token == nil {
            let session: SyncAPI.Session
            do { session = try await old.signInToUpgrade(username: link.username, authKey: keys.authKey, deviceName: SyncManager.serverDeviceName) }
            catch SyncError.signedOut { throw SyncError.wrongPassphrase }
            try check(start)
            (token, device) = (session.token, session.device)
            old = old.with(token: token)
        }
        let wrapped = try await old.bundle()
        try check(start)
        var bundle = try openBundle(wrapped, masterKey: keys.masterKey)
        bundle.moveToVersion2()
        bundle.startRotation(device: device, linked: link.space, now: Self.nowMillis)
        let revision = (wrapped.revision ?? 0) + 1
        let sealed = try bundle.seal(masterKey: keys2.masterKey, revision: revision)
        do {
            _ = try await SyncClient(server: link.server, token: token).upgrade(username: link.username, authKey: keys.authKey, new: keys2,
                                                                                     kdf: kdf2, bundle: sealed)
        } catch SyncError.signedOut { throw SyncError.wrongPassphrase }
        try check(start)
        self.link?.version = 2
        self.link?.salt = kdf2.salt
        self.link?.deviceID = device
        self.link?.rotationPending = nil
        engine?.state.clock.device = device
        pendingState?.clock.device = device
        secrets?.masterKey = keys2.masterKey
        secrets?.token = token
        try adopt(bundle, revision: revision)
        guard link.space != nil else { return }
        do { try await performSync() } catch SyncError.cancelled { throw SyncError.cancelled } catch {
            // The account has moved; the next sync finishes the rotation.
            syncLog.error("Finishing the move to version 2 later: \((error as? SyncError)?.logDescription ?? error.localizedDescription, privacy: .public)")
        }
    }

    /// Accepts a server certificate the user confirmed after it changed (spec 7.1): pins its key from now on.
    func trustCertificate(_ certificate: SyncCertificate) {
        guard link != nil else { return }
        link?.server.pin = certificate.spkiSHA256
        save()
    }

    /// The account's spaces, named by their `profile` records.
    func spaces() async throws -> [SyncSpaceSummary] {
        guard let client, client.token != nil else { throw SessionError.notSignedIn }
        try await refreshBundle()
        guard let secrets else { throw SessionError.notSignedIn }
        let start = generation
        let bundle = try SyncBundle(plaintext: secrets.bundle)
        let elsewhere = spacesLinkedElsewhere()
        var result: [SyncSpaceSummary] = []
        for (id, keys) in bundle.spaces {
            // During a rotation the name may still be under the old keys; it is only shown (version 2, section 3.5).
            let ids = Set([keys.idKey, keys.currentIDKey].map { SyncCrypto.recordID(idKey: $0, collection: SyncEngine.profile, naturalKey: "profile") })
            var name: String?, colour: String?, since: Int64 = 0, limit = SyncReadLimit()
            pages: while true {
                let page = try await client.records(since: since, space: id)
                try check(start)
                for envelope in page.records where envelope.collection == SyncEngine.profile && ids.contains(envelope.id) && !envelope.deleted {
                    let aad = SyncCrypto.recordAAD(space: id, collection: envelope.collection, id: envelope.id)
                    if let nonce = envelope.nonce, let ciphertext = envelope.ciphertext,
                       let plaintext = keys.everyKey.lazy.compactMap({ try? SyncCrypto.open(.init(nonce: nonce, ciphertext: ciphertext), key: $0, aad: aad) }).first,
                       let payload = try? JSONValue.decode(plaintext), payload["deleted"]?.bool != true {
                        name = payload["name"]?.string
                        colour = payload["colour"]?.string
                    }
                }
                if name != nil || !page.more { break pages }
                try limit.take(page, since: since)
                since = page.cursor
            }
            result.append(SyncSpaceSummary(id: id, name: name ?? "Unnamed space", colour: colour, linkedElsewhere: elsewhere.contains(id)))
        }
        return result.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    /// Adds a new space to the account's bundle and links this profile to it.
    func linkNewSpace() async throws {
        guard let client, client.token != nil, let masterKey = secrets?.masterKey else { throw SessionError.notSignedIn }
        let start = generation
        var current = try await client.bundle()
        for _ in 0..<3 {
            try check(start)
            var bundle = try openBundle(current, masterKey: masterKey)
            let space = bundle.addSpace()
            let revision = (current.revision ?? 0) + 1
            do {
                _ = try await client.putBundle(try bundle.seal(masterKey: masterKey, revision: revision))
                try check(start)
                secrets?.bundle = bundle.plaintext
                link?.bundleRevision = revision
                try storeSecrets()
                try use(space: space)
                return
            } catch SyncError.bundleConflict(let latest) {
                current = latest
            }
        }
        throw SyncError.bundleConflict(current)
    }

    /// Links this profile to a space already in the account.
    func linkExistingSpace(_ space: String) throws {
        guard secrets != nil else { throw SessionError.notSignedIn }
        guard !spacesLinkedElsewhere().contains(space) else { throw SessionError.spaceInUse }
        try use(space: space)
    }

    private func use(space: String) throws {
        guard link != nil else { throw SessionError.notSignedIn }
        link?.space = space
        engine = nil
        pendingState = nil
        secrets?.oldIDKeys = nil
        try prepareEngine()
        save()
    }

    // MARK: First sync

    /// The space's keys are being changed and this device can't help: it knows none of its records (section 3.5).
    private func requireSettledSpace() throws {
        if engine?.keys.dataKeyNext != nil { throw SyncError.rotationElsewhere }
    }

    /// The user confirmed no other device is left to finish the key change: every record that opens counts as known.
    func finishAsOnlyDevice() async throws {
        try await exclusive { try await finishRotation(trustsAll: true) }
    }

    /// Downloads the whole space and works out what merging would do, without changing anything (spec 6.3).
    func prepareFirstSync() async throws -> SyncFirstSyncPlan {
        guard let client, client.token != nil, let engine else { throw SessionError.notSignedIn }
        guard link?.accountVersion == 2 else { throw SyncError.needsUpgrade }
        let start = generation
        try await refreshBundle()
        try requireSettledSpace()
        let envelopes: [SyncAPI.Envelope], cursor: Int64
        (envelopes, cursor) = try await downloadAll(client, space: engine.space, start: start)
        var trial = SyncEngine(space: engine.space, keys: self.engine?.keys ?? engine.keys,
                               state: SyncSpaceState(device: engine.state.clock.device), deviceName: engine.deviceName)
        try requireSettledSpace()
        trial.adopt(trial.keys, oldIDKeys: [])
        var data = local.syncData
        let localVisits = Set(data.history.map(\.id)), localDays = data.settings.historyRetentionDays
        var skipped = 0, removedVisits = 0
        for chunk in try await openInChunks(envelopes, keys: trial.keys, space: trial.space, start: start) {
            let result = trial.apply(chunk, to: &data)
            skipped += result.skipped
            removedVisits += result.removedVisits
            await Task.yield()
            try check(start)
        }
        trial.state.sharedMerged = true
        trial.capture(data)
        // A shorter retention in the space drops older local history here (spec 5.6): say how much.
        let cutoff = SyncEngine.retentionCutoff(data.settings)
        let pruned = cutoff.map { cutoff in data.history.filter { localVisits.contains($0.id) && SyncEngine.seconds($0.visited) < cutoff }.count } ?? 0
        var downloads: [String: Int] = [:]
        // Other devices' tabs and extensions are shown or offered, not added.
        for envelope in envelopes where !envelope.deleted && ![SyncEngine.tabs, SyncEngine.extensions, SyncEngine.tabGroups].contains(envelope.collection) {
            downloads[envelope.collection, default: 0] += 1
        }
        return SyncFirstSyncPlan(envelopes: envelopes, cursor: cursor, uploads: trial.waitingCounts(data), downloads: downloads,
                                 skipped: skipped, removedVisits: removedVisits, prunedVisits: pruned,
                                 retentionDays: data.settings.historyRetentionDays != localDays ? data.settings.historyRetentionDays : nil,
                                 addOns: data.extensions.map { mine in
                                     trial.extensionSuggestions(installed: mine).filter { $0.kind == .firefox && $0.permissions != nil }.map(\.name)
                                 })
    }

    /// Decrypts records off the main actor and returns them in chunks to apply one at a time, so a large history
    /// doesn't hold up the window. Everything but history comes first, so settings (the history retention among them)
    /// and `history-clear` commands are in place before visits.
    private func openInChunks(_ envelopes: [SyncAPI.Envelope], keys: SyncSpaceKeys, space: String, start: Int) async throws -> [[SyncEngine.Opened]] {
        let ordered = envelopes.filter { $0.collection != SyncEngine.history } + envelopes.filter { $0.collection == SyncEngine.history }
        var chunks: [[SyncEngine.Opened]] = []
        var index = 0
        while index < ordered.count {
            let slice = Array(ordered[index..<min(index + 2000, ordered.count)])
            chunks.append(await Task.detached(priority: .userInitiated) { SyncEngine.open(slice, space: space, keys: keys) }.value)
            try check(start)
            index += slice.count
        }
        return chunks
    }

    /// Decrypts one page of records off the main actor.
    private func open(_ envelopes: [SyncAPI.Envelope]) async -> [SyncEngine.Opened] {
        guard let engine, !envelopes.isEmpty else { return [] }
        let space = engine.space, keys = engine.keys
        return await Task.detached(priority: .userInitiated) { SyncEngine.open(envelopes, space: space, keys: keys) }.value
    }

    private func downloadAll(_ client: SyncClient, space: String, start: Int) async throws -> ([SyncAPI.Envelope], Int64) {
        var envelopes: [SyncAPI.Envelope] = [], since: Int64 = 0, limit = SyncReadLimit()
        while true {
            let page = try await client.records(since: since, space: space)
            try check(start)
            try await noteBundleRevision(page.bundleRevision)
            try check(start)
            try limit.take(page, since: since)
            envelopes += page.records
            if !page.more { return (envelopes, page.cursor) }
            since = page.cursor
        }
    }

    // MARK: One at a time

    private var busy = false
    private var waiting: [(id: UUID, turn: CheckedContinuation<Bool, Never>)] = []

    /// Runs syncs, first syncs, passphrase changes and device removals one after another, never interleaved at their
    /// awaits: each of them may change the keys (spec 3.5), and none may write back keys or state another replaced.
    /// One that is cancelled while it waits stops waiting.
    private func exclusive<T>(_ body: () async throws -> T) async throws -> T {
        if busy {
            let id = UUID()
            let mine = await withTaskCancellationHandler {
                await withCheckedContinuation { turn in
                    if Task.isCancelled { turn.resume(returning: false) } else { waiting.append((id, turn)) }
                }
            } onCancel: {
                Task { @MainActor in self.stopWaiting(id) }
            }
            guard mine else { throw SyncError.cancelled }
        } else {
            busy = true
        }
        defer {
            if waiting.isEmpty { busy = false } else { waiting.removeFirst().turn.resume(returning: true) }
        }
        return try await body()
    }

    private func stopWaiting(_ id: UUID) {
        guard let index = waiting.firstIndex(where: { $0.id == id }) else { return }
        waiting.remove(at: index).turn.resume(returning: false)
    }

    /// Merges as planned (against the local data as it is now), then syncs.
    func commitFirstSync(_ plan: SyncFirstSyncPlan) async throws {
        try await exclusive { try await performFirstSync(plan) }
    }

    private func performFirstSync(_ plan: SyncFirstSyncPlan) async throws {
        guard var engine else { throw SessionError.notSignedIn }
        let start = generation
        engine.state = SyncSpaceState(device: engine.state.clock.device)
        engine.adopt(engine.keys, oldIDKeys: [])
        var skipped = 0
        // Each chunk is applied against the local data as it is then, so nothing done meanwhile is lost.
        for chunk in try await openInChunks(plan.envelopes, keys: engine.keys, space: engine.space, start: start) {
            var data = local.syncData
            let result = engine.apply(chunk, to: &data)
            if result.changedLocal {
                local.applySyncData(data)
                engine.settle(result.accepted, applied: data, actual: local.syncData)
            }
            skipped += result.skipped
            await Task.yield()
            try check(start)
        }
        engine.state.sharedMerged = true
        engine.capture(local.syncData)
        engine.state.cursor = plan.cursor
        engine.state.merged = true
        engine.state.joined = SyncClock.currentMillis()
        engine.state.extensionsConfirmed = plan.addOns != nil
        engine.state.resynced = SyncEngine.keyDigest(engine.keys.dataKey)
        lastSkipped = skipped
        // Only the state is this merge's: the keys are whatever the session has now (a bundle adopted meanwhile).
        if let current = self.engine?.keys { engine.adopt(current, oldIDKeys: secrets?.oldIDKeys ?? []) }
        self.engine = engine
        save()
        try await performSync()
    }

    var needsFirstSync: Bool { isLinked && state?.merged != true }

    // MARK: Sync

    struct Report: Equatable {
        var received = 0
        var sent = 0
        var skipped = 0
    }

    /// Stamps local changes now, so they carry the time they were made.
    func captureLocalChanges() {
        guard let changed = engine?.capture(local.syncData), changed > 0 else { return }
        save()
    }

    /// The local data as the last page of the sync under way left it: with nothing changed since, there is nothing to
    /// stamp before the next page. (Everything is stamped again before uploading.)
    private var applied: SyncLocalData?

    /// Late history removals the user answered, by stamp, and those of them the user refused.
    private var answeredRemovals: Set<String> = [], keptRemovals: Set<String> = []

    /// The user's answer to a `SyncLateRemoval`; the next sync goes on with it.
    func answer(_ removal: SyncLateRemoval, keep: Bool) {
        answeredRemovals.formUnion(removal.stamps)
        guard keep else { return }
        keptRemovals.formUnion(removal.stamps)
        // Another device may have deleted these visits already: they go on as new ones (spec 5.6).
        var data = local.syncData, old: Set<UUID> = []
        for index in data.history.indices where removal.ids.contains(data.history[index].id) {
            old.insert(data.history[index].id)
            data.history[index].id = UUID()
        }
        guard !old.isEmpty else { return }
        engine?.historyDeleted(old)
        local.applySyncData(data)
        engine?.historyAdded()
        save()
    }

    /// Applies a page of records to the local data. Nothing waits between reading the local data and applying to it,
    /// so nothing the user does meanwhile is lost.
    private func apply(_ records: [SyncEngine.Opened]) -> SyncEngine.ApplyResult? {
        if applied == nil || applied != local.syncData { captureLocalChanges() }
        guard engine != nil else { return nil }
        var data = local.syncData
        guard let result = engine?.apply(records, to: &data, keepingHistoryFrom: keptRemovals) else { return nil }
        if result.changedLocal {
            appliedUnsaved = true
            local.applySyncData(data)
            engine?.settle(result.accepted, applied: data, actual: local.syncData)
        }
        applied = local.syncData
        return result
    }

    /// One sync: local changes, then the server's since the cursor (all of it when the server purged deletions this
    /// device hasn't seen, or it has been away more than 180 days), then uploads.
    @discardableResult
    func sync() async throws -> Report {
        try await exclusive { try await performSync() }
    }

    /// This device still has to read the whole space after a key rotation, and send what was lost in it (section 3.5, step 5).
    private var owesResync: Bool {
        guard let engine, engine.keys.version == 2, engine.keys.dataKeyNext == nil else { return false }
        return engine.state.resynced != SyncEngine.keyDigest(engine.keys.dataKey)
    }

    @discardableResult
    private func performSync() async throws -> Report {
        var total = Report()
        for _ in 0..<5 {
            let report: Report
            do { report = try await syncOnce() } catch SyncError.staleBundle {
                // The keys changed while sending (a rotation, spec 3.5): read them again, then go on.
                try await refreshBundle()
                continue
            }
            total.received += report.received
            total.sent += report.sent
            total.skipped = report.skipped
            if !owesResync { return total }
        }
        throw SyncError.staleBundle
    }

    /// When a record was refused for its stamp, by both clocks: a jump of the wall clock means it was wrong.
    private var refusedFuture: (wall: Date, steady: ContinuousClock.Instant)?

    private var futureResyncDue: Bool {
        if let since = state?.futureResync, Date().timeIntervalSince(since) > 86_400 { return true }
        guard let refusedFuture else { return false }
        let steady = ContinuousClock.now - refusedFuture.steady
        return Date().timeIntervalSince(refusedFuture.wall) - Double(steady.components.seconds) > 3600
    }

    private func syncOnce() async throws -> Report {
        guard let client, client.token != nil, let space = engine?.space, let state = engine?.state else {
            throw SessionError.notSignedIn
        }
        let start = generation
        var report = Report()
        captureLocalChanges()
        var full = (state.lastSync.map { Date().timeIntervalSince($0) > 180 * 86_400 } ?? false) || owesResync || futureResyncDue
        var since = full ? 0 : state.cursor
        var seen: Set<String> = [], limit = SyncReadLimit(), fromFuture = 0
        let resynced = engine.flatMap { $0.keys.dataKeyNext == nil ? SyncEngine.keyDigest($0.keys.dataKey) : nil }, owed = owesResync
        applied = nil
        defer { applied = nil }
        while true {
            let page = try await client.records(since: since, space: space)
            try check(start)
            try await noteBundleRevision(page.bundleRevision)
            try check(start)
            if !full, since > 0, since < page.oldest {
                // Deletions were purged, or the server was restored from a backup (spec 7.7): read everything.
                full = true
                since = 0
                seen = []
                continue
            }
            try limit.take(page, since: since)
            let opened = await open(page.records)
            try check(start)
            // The sync stops here, with this page unread, until the user has answered.
            if let late = engine?.lateHistoryRemoval(opened, from: local.syncData.history, answered: answeredRemovals) { throw late }
            guard let result = apply(opened) else { throw SyncError.cancelled }
            report.received += result.applied
            report.skipped += result.skipped
            fromFuture += result.fromFuture
            if full {
                // An id that holds nothing, or something this device refuses, counts as absent.
                for record in opened where record.envelope.space == space && SyncEngine.collections.contains(record.envelope.collection)
                    && engine?.counts(record) == true {
                    seen.insert(SyncSpaceState.key(record.envelope.collection, record.envelope.id))
                }
            }
            since = page.cursor
            if !page.more { break }
        }
        // What the server lacks is sent again; nothing here is dropped for it (spec 7.7).
        if full, engine?.keys.dataKeyNext == nil {
            engine?.reconcile(seen: seen, afterRotation: owed)
            // Only if the keys are still the ones it was read with.
            if let resynced, engine?.keys.version == 2, engine.map({ SyncEngine.keyDigest($0.keys.dataKey) }) == resynced { engine?.state.resynced = resynced }
        }
        if fromFuture > 0 {
            if engine?.state.futureResync == nil || full { engine?.state.futureResync = Date() }
            if refusedFuture == nil || full { refusedFuture = (Date(), .now) }
        } else if full {
            engine?.state.futureResync = nil
            refusedFuture = nil
        }
        // This device's pinned tabs and groups were matched with the space's while it was read (section 5.12).
        if engine?.keys.version == 2, engine?.keys.dataKeyNext == nil, local.syncData.shared != nil { engine?.state.sharedMerged = true }
        // With every record applied, the retention setting is the space's (spec 5.6).
        let cutoff = engine?.spaceRetentionCutoff()
        engine?.pruneHistory(olderThan: cutoff)
        engine?.state.cursor = since
        save()
        // A rotation that fails here (offline, or a server refusing) doesn't hold up this device's changes: uploads are
        // safe mid-rotation. Its error is reported once they are sent.
        var maintenanceError: (any Error)?
        do {
            try await maintainKeys(start: start)
        } catch {
            try check(start)
            maintenanceError = error
            syncLog.error("Key rotation will be tried again: \((error as? SyncError)?.logDescription ?? error.localizedDescription, privacy: .public)")
        }
        // A rotation has just finished: the whole space is read again before anything is sent (section 3.5, step 4).
        if owesResync { return report }
        report.sent = try await upload(client, start: start)
        try check(start)
        engine?.state.lastSync = Date()
        if engine?.keys.dataKeyNext == nil { engine?.state.lastSettled = Self.nowMillis }
        lastSkipped = report.skipped
        overLimit = engine?.overLimit(local.syncData) ?? 0
        save()
        if let maintenanceError { throw maintenanceError }
        return report
    }

    private func upload(_ client: SyncClient, start: Int) async throws -> Int {
        captureLocalChanges()
        guard engine != nil else { return 0 }
        var sent = try await uploadHistory(client, start: start)
        guard let engine else { return sent }
        tooLarge = engine.tooLarge(maxRecordBytes: limits.recordBytes)
        // Sealed with the keys of this bundle revision, which the server checks (spec 7.7).
        let pending = engine.pendingUploads(maxRecordBytes: limits.recordBytes), revision = link?.bundleRevision ?? 0
        var batch: [SyncEngine.Upload] = [], bytes = 0
        func flush() async throws {
            guard !batch.isEmpty else { return }
            _ = try await client.post(batch.map(\.envelope), bundleRevision: revision)
            try check(start)
            self.engine?.markUploaded(batch)
            sent += batch.count
            batch = []
            bytes = 0
            save()
        }
        for upload in pending {
            let size = (upload.envelope.ciphertext?.count ?? 0) * 4 / 3 + 256
            if batch.count >= limits.batchRecords || bytes + size > limits.batchBytes * 9 / 10 { try await flush() }
            batch.append(upload)
            bytes += size
        }
        try await flush()
        return sent
    }

    /// History deletions first (so they arrive before a `history-clear` command), then new visits in batches within the
    /// server's limits, encrypted off the main actor (spec 5.6). The state file is saved every few seconds meanwhile.
    private func uploadHistory(_ client: SyncClient, start: Int) async throws -> Int {
        var sent = 0, lastSave = Date()
        let batchLimit = max(1, limits.batchRecords)
        func saveNowAndThen() {
            if Date().timeIntervalSince(lastSave) > 5 { save(); lastSave = Date() }
        }
        /// Deletions go as tombstones (spec 5.1), each with its own stamp, encrypted off the main actor.
        func sendDeletions() async throws {
            let ids = engine?.pendingHistoryDeletions ?? []
            var index = 0
            while index < ids.count {
                let chunk = Array(ids[index..<min(index + batchLimit, ids.count)])
                guard let records = engine?.historyTombstones(chunk), let current = engine else { throw SyncError.cancelled }
                let space = current.space, keys = current.keys, revision = link?.bundleRevision ?? 0
                let envelopes = await Task.detached(priority: .utility) {
                    SyncEngine.seal(records, space: space, keys: keys, maxRecordBytes: .max)
                }.value
                try check(start)
                _ = try await client.post(envelopes, bundleRevision: revision)
                try check(start)
                engine?.historyDeletionsSent(envelopes)
                sent += envelopes.count
                index += chunk.count
                saveNowAndThen()
            }
        }
        try await sendDeletions()
        let data = local.syncData
        let pending = engine?.pendingVisits(data.history, cutoff: SyncEngine.retentionCutoff(data.settings)) ?? []
        var index = 0
        while index < pending.count {
            var batch: [HistoryRecord] = [], bytes = 0
            while index < pending.count, batch.count < batchLimit {
                let visit = pending[index]
                let size = (visit.url.utf8.count + min(visit.title.utf8.count, 4096 * 4) + 200) * 4 / 3 + 256
                if !batch.isEmpty, bytes + size > limits.batchBytes * 9 / 10 { break }
                batch.append(visit)
                bytes += size
                index += 1
            }
            guard let current = engine else { throw SyncError.cancelled }
            let payloads = engine?.visitPayloads(batch) ?? []
            let records = payloads.map { (collection: SyncEngine.history, id: $0.id.uuidString.lowercased(), payload: $0.payload) }
            let space = current.space, keys = current.keys, maxBytes = limits.recordBytes, revision = link?.bundleRevision ?? 0
            let envelopes = await Task.detached(priority: .utility) {
                SyncEngine.seal(records, space: space, keys: keys, maxRecordBytes: maxBytes)
            }.value
            try check(start)
            if !envelopes.isEmpty {
                _ = try await client.post(envelopes, bundleRevision: revision)
                try check(start)
            }
            let posted = Set(envelopes.map(\.id))
            let uploaded = payloads.filter { posted.contains($0.id.uuidString.lowercased()) }
                .map { (id: $0.id, visited: $0.visited, digest: SyncCrypto.shortDigest($0.payload.canonicalData)) }
            engine?.visitsUploaded(uploaded)
            // A visit deleted here while it was on its way is deleted again.
            let still = Set(local.syncData.history.map(\.id))
            let gone = Set(uploaded.map(\.id)).subtracting(still)
            if !gone.isEmpty { engine?.historyDeleted(gone) }
            sent += envelopes.count
            saveNowAndThen()
        }
        try await sendDeletions()
        return sent
    }

    /// Re-reads the bundle when the server has a newer revision (spec 3.2). An older one is an error.
    private func noteBundleRevision(_ revision: Int64) async throws {
        guard let link else { return }
        if revision < link.bundleRevision { throw SyncError.bundleRollback }
        if revision > link.bundleRevision { try await refreshBundle() }
    }

    private func refreshBundle() async throws {
        guard let client, let masterKey = secrets?.masterKey, link != nil else { return }
        let start = generation
        let wrapped = try await client.bundle()
        try check(start)
        // A bundle this masterKey can't open is an error to show; the token is kept. (After a passphrase change on
        // another device, the server signs this one out, which is reported as such.)
        let bundle: SyncBundle
        do {
            bundle = try openBundle(wrapped, masterKey: masterKey)
        } catch SyncError.wrongPassphrase {
            // A passphrase change whose answer never came did reach the server.
            guard let next = secrets?.next, let changed = try? openBundle(wrapped, masterKey: next.masterKey) else { throw SyncError.damagedBundle }
            secrets?.masterKey = next.masterKey
            secrets?.next = nil
            link?.salt = next.salt
            bundle = changed
        }
        try adopt(bundle, revision: wrapped.revision ?? 0)
    }

    /// Opens a bundle from the server: with this account's `masterKey`, with its own revision inside, and no older than
    /// the newest this device has seen (spec 3.2).
    private func openBundle(_ wrapped: SyncAPI.Bundle, masterKey: Data) throws -> SyncBundle {
        if let known = link?.bundleRevision, (wrapped.revision ?? 0) < known { throw SyncError.bundleRollback }
        return try SyncBundle.open(wrapped, masterKey: masterKey, version: link?.accountVersion ?? 2)
    }

    /// Keeps a bundle the server has stored as `revision`, and uses its keys from now on.
    private func adopt(_ bundle: SyncBundle, revision: Int64) throws {
        if let secrets { self.secrets?.oldIDKeys = Self.oldIDKeys(secrets, space: link?.space, now: bundle) }
        secrets?.bundle = bundle.plaintext
        link?.bundleRevision = revision
        try storeSecrets()
        if link?.space != nil { try prepareEngine() }
        save()
    }

    /// After a 401: the token is forgotten, the keys and link are kept for signing in again.
    func forgetToken() {
        guard secrets?.token != nil else { return }
        secrets?.token = nil
        try? storeSecrets()
    }

    // MARK: Account changes

    /// Changes the passphrase, and with it starts rotating every space's data key (spec 3.5, 3.6), which it then
    /// finishes. If finishing is interrupted, the next sync finishes it.
    func changePassphrase(current: String, new: String) async throws {
        try await exclusive { try await performPassphraseChange(current: current, new: new) }
    }

    private func performPassphraseChange(current: String, new: String) async throws {
        guard let client, client.token != nil, let username = link?.username, let device = link?.deviceID else { throw SessionError.notSignedIn }
        guard new.precomposedStringWithCanonicalMapping.count >= SyncCrypto.minimumPassphraseLength else { throw SessionError.weakPassphrase }
        guard link?.accountVersion == 2, secrets != nil else { throw SyncError.needsUpgrade }
        let start = generation
        if secrets?.next != nil { try await refreshBundle() }
        guard let known = secrets?.masterKey else { throw SessionError.notSignedIn }
        let wrapped = try await client.bundle()
        try check(start)
        var bundle = try openBundle(wrapped, masterKey: known)
        let kdf = Self.newKDF()
        let keys = try await Self.derive(username, new, kdf)
        try check(start)
        bundle.startRotation(device: device, linked: link?.space, now: Self.nowMillis)
        let next = (wrapped.revision ?? 0) + 1
        let sealed = try bundle.seal(masterKey: keys.masterKey, revision: next)
        secrets?.next = .init(masterKey: keys.masterKey, salt: kdf.salt)
        try storeSecrets()
        let revision: Int64
        do {
            revision = try await client.changePassphrase(username: username, new: keys, kdf: kdf, bundle: sealed) { currentKDF in
                let old = try await Self.derive(username, current, currentKDF)
                try self.check(start)
                guard old.masterKey == known else { throw SyncError.wrongPassphrase }
                return old
            }
        } catch SyncError.signedOut {
            throw SyncError.wrongPassphrase
        }
        try check(start)
        if revision != next { syncLog.error("The server stored the new key bundle under another revision") }
        secrets?.masterKey = keys.masterKey
        secrets?.next = nil
        link?.salt = kdf.salt
        try adopt(bundle, revision: revision)
        do {
            if isLinked, !needsFirstSync { try await performSync() }
        } catch SyncError.cancelled {
            throw SyncError.cancelled
        } catch {
            // The passphrase did change; the next sync finishes the rotation.
            syncLog.error("Rotating the keys after a passphrase change will finish later: \((error as? SyncError)?.logDescription ?? error.localizedDescription, privacy: .public)")
        }
    }

    func devices() async throws -> [SyncAPI.Device] {
        guard let client, client.token != nil else { throw SessionError.notSignedIn }
        return try await client.devices()
    }

    /// Removes a device from the account, and its open tabs from the space (spec 5.7), then rotates the data keys so
    /// it can't read what is written from now on (spec 3.5). A rotation that can't finish now is done by a later sync.
    func removeDevice(_ id: String) async throws {
        try await exclusive { try await performDeviceRemoval(id) }
    }

    private func performDeviceRemoval(_ id: String) async throws {
        guard let client, client.token != nil else { throw SessionError.notSignedIn }
        let start = generation
        // Noted first: if the answer is lost, the keys still change.
        let pending = link?.rotationPending
        link?.rotationPending = true
        save()
        do { try await client.removeDevice(id) } catch SyncError.server(let status, let code, let message, let retry) where status < 500 {
            // The server refused, so the device is still there.
            try check(start)
            link?.rotationPending = pending
            save()
            throw SyncError.server(status: status, code: code, message: message, retryAfter: retry)
        }
        try check(start)
        engine?.deleteTabs(ofDevice: id)
        save()
        // Version 1's rotation leaves too much behind: the account's move to version 2 starts a full one.
        guard link?.accountVersion == 2 else { return }
        try await beginRotation()
        if isLinked, !needsFirstSync { try await performSync() }
    }

    // MARK: Key rotation (spec 3.5)

    private var rotating = false

    nonisolated static var nowMillis: Int64 { Int64((Date().timeIntervalSince1970 * 1000).rounded(.down)) }

    /// Before each sync's uploads: a rotation still to start (a device was removed), or one to finish.
    private func maintainKeys(start: Int) async throws {
        guard link?.accountVersion == 2 else { return }
        if link?.rotationPending == true { try await beginRotation() }
        try await finishRotation()
        try check(start)
    }

    /// Step 1 alone: fresh keys for every space, giving up any rotation under way (spec 3.5).
    func beginRotation() async throws {
        guard let client, client.token != nil, let masterKey = secrets?.masterKey, let device = link?.deviceID else {
            throw SessionError.notSignedIn
        }
        let start = generation
        var current = try await client.bundle()
        var started = false
        for _ in 0..<5 {
            try check(start)
            var bundle = try openBundle(current, masterKey: masterKey)
            guard bundle.startRotation(device: device, linked: link?.space, now: Self.nowMillis) else { started = true; break }
            let revision = (current.revision ?? 0) + 1
            do {
                _ = try await client.putBundle(try bundle.seal(masterKey: masterKey, revision: revision))
                try check(start)
                try adopt(bundle, revision: revision)
                started = true
                break
            } catch SyncError.bundleConflict(let latest) {
                current = latest
            }
        }
        guard started else { throw SyncError.bundleConflict(current) }
        link?.rotationPending = nil
        save()
    }

    /// Steps 2 and 3 for this profile's space, when this device should do them (its own rotation, or another's that stalled):
    /// the records this device knows are sealed again with the new keys, then those replace the old. Safe to repeat, and to run
    /// on two devices at once. `trustsAll`: the user said no other device is left.
    private func finishRotation(trustsAll: Bool = false) async throws {
        guard !rotating, let client, client.token != nil, let masterKey = secrets?.masterKey, let device = link?.deviceID, let space = link?.space,
              link?.accountVersion == 2 else { return }
        /// A device that hadn't joined before the rotation started knows no records, and would empty the space.
        func isMine(_ bundle: SyncBundle) -> Bool {
            guard let started = bundle.rotationStarted(space) else { return false }
            if trustsAll { return true }
            guard let state = engine?.state, state.merged == true, (state.joined ?? 0) < started else { return false }
            let settled = state.lastSettled ?? state.lastSync.map { Int64($0.timeIntervalSince1970 * 1000) }
            return bundle.shouldFinishRotation(of: space, device: device, lastSettled: settled, now: Self.nowMillis)
        }
        guard let known = secrets.flatMap({ try? SyncBundle(plaintext: $0.bundle) }), isMine(known) else { return }
        rotating = true
        defer { rotating = false }
        let start = generation
        // The server's limits decide which records can be sent again: read them now, not from before a restart.
        let info = try await client.info()
        try check(start)
        limits = info.limits
        /// The key the space's records were sealed again with.
        var done: Data?
        for _ in 0..<8 {
            let wrapped = try await client.bundle()
            try check(start)
            let bundle = try openBundle(wrapped, masterKey: masterKey)
            let revision = wrapped.revision ?? 0
            if revision > (link?.bundleRevision ?? 0) { try adopt(bundle, revision: revision) }
            guard isMine(bundle), let keys = bundle.spaces[space], let next = keys.dataKeyNext else { return }
            if done != next {
                do {
                    try await sealAgain(space, keys: keys, bundleRevision: revision, trustsAll: trustsAll, start: start)
                } catch SyncError.staleBundle {
                    continue
                }
                done = next
            }
            var finished = bundle
            finished.finishRotation(space: space, next: next)
            do {
                _ = try await client.putBundle(try finished.seal(masterKey: masterKey, revision: revision + 1))
                try check(start)
                try adopt(finished, revision: revision + 1)
                syncLog.info("Finished rotating the space's keys")
                return
            } catch SyncError.bundleConflict {
                try check(start)
            }
        }
        // Until the last step is stored, the old keys still open what is there: never pass that off as done.
        throw SyncError.rotationUnfinished
    }

    /// Step 2 for the space: reads every record and sends again the ones this device knows, sealed with `dataKeyNext` under ids
    /// from `idKeyNext`, on condition nobody wrote them since. Every other id gets a void record. Records sent again come back
    /// later in the same read, done; so do ones other devices write meanwhile.
    private func sealAgain(_ space: String, keys: SyncSpaceKeys, bundleRevision: Int64, trustsAll: Bool, start: Int) async throws {
        guard let client, let knowledge = engine?.knowledge(history: local.syncData.history, trustsAll: trustsAll) else { return }
        // Records sent again come back in the same read, so more of them are allowed; none are kept.
        var since: Int64 = 0, limit = SyncReadLimit(maxRecords: SyncReadLimit.records * 4, maxBytes: nil)
        let batchLimit = max(1, limits.batchRecords), byteLimit = limits.batchBytes * 9 / 10, maxRecordBytes = limits.recordBytes
        while true {
            let page = try await client.records(since: since, space: space)
            try check(start)
            // The bundle changed since: what it says now decides what to do.
            guard page.bundleRevision == bundleRevision else { throw SyncError.staleBundle }
            try limit.take(page, since: since)
            let records = page.records
            let out = await Task.detached(priority: .utility) {
                SyncEngine.reseal(records, space: space, keys: keys, knowledge: knowledge, maxRecordBytes: maxRecordBytes)
            }.value
            try check(start)
            if out.tooLarge > 0 { syncLog.error("Key rotation removed \(out.tooLarge, privacy: .public) records larger than the server now takes") }
            if out.unknown > 0 { syncLog.info("Key rotation emptied \(out.unknown, privacy: .public) records this device didn't know") }
            var index = 0
            while index < out.groups.count {
                var batch: [SyncAPI.Envelope] = [], bytes = 0
                while index < out.groups.count {
                    let group = out.groups[index]
                    let size = group.reduce(0) { $0 + ($1.ciphertext?.count ?? 0) * 4 / 3 + 256 }
                    if !batch.isEmpty, batch.count + group.count > batchLimit || bytes + size > byteLimit { break }
                    batch += group
                    bytes += size
                    index += 1
                }
                _ = try await client.post(batch, bundleRevision: bundleRevision)
                try check(start)
            }
            for (name, record) in out.changed where engine?.state.known?[name]?.stamp == record.stamp { engine?.state.known?[name] = record }
            if !page.more { save(); return }
            since = page.cursor
        }
    }

    #if DEBUG
    /// For tests of rotations that started earlier.
    func joinedLongAgo() { engine?.state.joined = 1 }
    func readsAllAgain() { engine?.state.resynced = nil }
    #endif

    // MARK: Pinned tabs and groups

    /// The space's pinned tabs and groups as they were last, for the windows at launch. Nil before they were first shared.
    var savedSharedTabs: SharedTabsData? {
        guard link?.accountVersion == 2, let state, state.sharedMerged == true else { return nil }
        return SyncEngine(space: link?.space ?? "", keys: SyncSpaceKeys(dataKey: Data(), idKey: Data()), state: state).sharedFromState()
    }

    /// Whether a shared tab the account no longer has was kept open; nil if it wasn't deleted, or never known.
    func sharedTabDeletion(_ id: UUID) -> Bool? {
        guard let record = state?.records[SyncSpaceState.key(SyncEngine.sharedTabs, id.uuidString.lowercased())], record.deleted else { return nil }
        return record.kept == true
    }

    // MARK: Installing add-ons (spec 5.10)

    var extensionsConfirmed: Bool { state?.extensionsConfirmed == true }

    var installsExtensions: Bool {
        get { link?.installsExtensions ?? true }
        set { link?.installsExtensions = newValue; save() }
    }

    /// Add-ons that couldn't be installed by themselves, by Firefox id.
    var addOnTries: [String: SyncAddOnTry] { state?.addOnTries ?? [:] }

    func noteAddOnTry(_ id: String, _ attempt: SyncAddOnTry?) {
        engine?.state.setAddOnTry(id, attempt)
        save()
    }

    /// A rotation of this space's keys isn't finished.
    var isRotating: Bool { engine?.keys.dataKeyNext != nil }

    func confirmExtensions() {
        engine?.state.extensionsConfirmed = true
        save()
    }

    // MARK: History, tabs and extensions

    /// The user deleted visits here (spec 5.6). Before the first sync nothing is known to delete.
    func historyDeleted(_ ids: Set<UUID>) {
        guard engine != nil, !needsFirstSync, !ids.isEmpty else { return }
        engine?.historyDeleted(ids)
        save()
    }

    /// Visits were added here: the engine indexes the local visits again next time.
    func historyAdded() {
        engine?.historyAdded()
    }

    /// The user cleared history here: other devices clear the same range (spec 5.6).
    func historyCleared(after: Date, before: Date) {
        guard engine != nil, !needsFirstSync else { return }
        engine?.historyCleared(after: after, before: before)
        save()
    }

    /// Asked for after every sync, so worked out again only when a device's tabs changed.
    var otherDevices: [SyncRemoteDevice] {
        guard let engine else { return [] }
        let versions = engine.remoteTabs().map { $0.id + " " + $0.changed }
        if let remoteTabs, remoteTabs.versions == versions { return remoteTabs.devices }
        let devices = engine.otherDevices()
        remoteTabs = (versions, devices)
        return devices
    }
    private var remoteTabs: (versions: [String], devices: [SyncRemoteDevice])?

    var extensionSuggestions: [SyncExtensionSuggestion] {
        guard let engine, !needsFirstSync else { return [] }
        return engine.extensionSuggestions(installed: local.syncExtensions)
    }

    func dismissSuggestion(_ id: String) {
        engine?.dismissSuggestion(id)
        save()
    }

    /// Spec 8: leaves local data as it is and forgets the link, token and keys. Signs this device out first.
    /// Anything still waiting on the network finds the generation changed and writes nothing back.
    func turnOff() async { await leave()() }

    /// Turn Off's part on this device, at once and whatever the server does. Returns what is left: telling the server.
    func leave() -> @MainActor () async -> Void {
        generation += 1
        cachedClient?.cancelRequests()
        // Not the client whose requests were just cancelled.
        let client = self.client.map { $0.with(token: $0.token) }
        // This device's open tabs leave the space with it (spec 5.7).
        let tabs = engine.flatMap { engine -> SyncAPI.Envelope? in
            var engine = engine
            return engine.state.records[SyncSpaceState.key(SyncEngine.tabs, engine.tabsID)]?.deleted == false ? engine.ownTabsDeletion() : nil
        }
        let revision = link?.bundleRevision ?? 0
        secretStore.delete(secretAccount)
        secrets = nil
        engine = nil
        pendingState = nil
        link = nil
        cachedClient = nil
        save()
        return {
            guard let client, client.token != nil else { return }
            if let tabs { _ = try? await client.post([tabs], bundleRevision: revision) }
            try? await client.signOut()
        }
    }
}
