import Foundation

/// Where a profile's synced data lives on this device: the app's ProfileStore, or memory in tests.
@MainActor protocol SyncLocalStore: AnyObject {
    var syncData: SyncLocalData { get }
    func applySyncData(_ data: SyncLocalData)
    /// Just the extension list, for suggestions, without reading anything else (the address book, say).
    var syncExtensions: [SyncExtension]? { get }
}

extension SyncLocalStore {
    var syncExtensions: [SyncExtension]? { syncData.extensions }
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
    private(set) var generation = 0
    private var cachedClient: SyncClient?

    /// The most a sync downloads; a server sending more is refused rather than filling the disk.
    static let maxRecordsPerSync = 250_000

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
        if let cachedClient, cachedClient.server == link.server, cachedClient.token == secrets?.token { return cachedClient }
        let client = SyncClient(server: link.server, token: secrets?.token)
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
        guard let link, let space = link.space, let secrets else { return }
        let bundle = try SyncBundle(plaintext: secrets.bundle)
        guard let keys = bundle.spaces[space] else { throw SessionError.spaceGone }
        if engine != nil {
            engine?.keys = keys
        } else {
            var prepared = SyncEngine(space: space, keys: keys, state: pendingState ?? SyncSpaceState(device: link.deviceID))
            prepared.openDiskState()
            engine = prepared
            pendingState = nil
        }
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
        let saved = SavedFile(link: link, state: engine?.diskState() ?? pendingState)
        Self.writer.async {
            do {
                try Self.encoder.encode(saved).write(to: file, options: .atomic)
            } catch {
                syncLog.error("Saving the sync state failed: \(error.localizedDescription, privacy: .public)")
            }
        }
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

    private static func derive(_ passphrase: String, salt: Data, memory: Int, iterations: Int) async throws -> SyncCrypto.Keys {
        try await Task.detached(priority: .userInitiated) {
            try SyncCrypto.deriveKeys(passphrase: passphrase, salt: salt, memoryKiB: memory, iterations: iterations)
        }.value
    }

    // MARK: Account

    /// Creates an account with an invite, with a first space for this profile, and signs this device in.
    func createAccount(server: SyncServerAddress, username: String, invite: String?, passphrase: String,
                       deviceName: String) async throws {
        guard passphrase.precomposedStringWithCanonicalMapping.count >= SyncCrypto.minimumPassphraseLength else {
            throw SessionError.weakPassphrase
        }
        let start = generation
        let client = SyncClient(server: server)
        let info = try await client.info()
        if info.registration == "closed" { throw SessionError.registrationClosed }
        let salt = SyncCrypto.random(SyncCrypto.saltBytes)
        let keys = try await Self.derive(passphrase, salt: salt, memory: SyncCrypto.defaultMemoryKiB, iterations: SyncCrypto.defaultIterations)
        var bundle = SyncBundle()
        let space = bundle.addSpace()
        // The server stores the first bundle as revision 1, which is also written inside it.
        var wrapped = try bundle.seal(masterKey: keys.masterKey, revision: 1)
        wrapped.revision = nil
        let session = try await client.createAccount(.init(
            username: username, invite: invite?.isEmpty == false ? invite : nil, authKey: keys.authKey,
            kdf: .init(salt: salt, memory: SyncCrypto.defaultMemoryKiB, iterations: SyncCrypto.defaultIterations),
            bundle: wrapped, deviceName: deviceName))
        try check(start)
        generation += 1
        limits = info.limits
        engine = nil
        pendingState = nil
        link = SyncLink(server: server, username: username, deviceID: session.device, deviceName: deviceName, bundleRevision: 1)
        secrets = SyncSecrets(token: session.token, masterKey: keys.masterKey, bundle: bundle.plaintext)
        try storeSecrets()
        try use(space: space)
    }

    /// Signs this device in with the passphrase. Also used after being signed out: the link and space are kept.
    func signIn(server: SyncServerAddress, username: String, passphrase: String, deviceName: String) async throws {
        let start = generation
        let client = SyncClient(server: server)
        let info = try await client.info()
        let kdf = try await client.prelogin(username: username)
        // Parameters weaker than the defaults, or a salt that isn't 16 bytes, are refused before any guessing helps (3.1).
        guard SyncCrypto.acceptable(memoryKiB: kdf.memory, iterations: kdf.iterations, salt: kdf.salt) else {
            throw SyncCrypto.CryptoError.unsupportedParameters
        }
        let keys = try await Self.derive(passphrase, salt: kdf.salt, memory: kdf.memory, iterations: kdf.iterations)
        let session: SyncAPI.Session
        do {
            session = try await client.signIn(username: username, authKey: keys.authKey, deviceName: deviceName)
        } catch SyncError.signedOut {
            throw SyncError.wrongPassphrase
        }
        let wrapped = try await client.with(token: session.token).bundle()
        try check(start)
        let sameAccount = link?.server.url == server.url && link?.username.lowercased() == username.lowercased()
        // Signing in again to the same account: a bundle older than the one this device saw is refused (3.2).
        if sameAccount, let known = link?.bundleRevision, (wrapped.revision ?? 0) < known { throw SyncError.bundleRollback }
        let bundle = try SyncBundle.open(wrapped, masterKey: keys.masterKey)
        generation += 1
        limits = info.limits
        let keepSpace = sameAccount ? link?.space : nil
        if keepSpace == nil { engine = nil; pendingState = nil }
        link = SyncLink(server: server, username: username, deviceID: session.device, deviceName: deviceName,
                        bundleRevision: wrapped.revision ?? 0, space: keepSpace, rotationPending: sameAccount ? link?.rotationPending : nil)
        secrets = SyncSecrets(token: session.token, masterKey: keys.masterKey, bundle: bundle.plaintext)
        try storeSecrets()
        if keepSpace != nil {
            engine?.state.clock.device = session.device
            pendingState?.clock.device = session.device
            try prepareEngine()
        }
        save()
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
            let engine = SyncEngine(space: id, keys: keys, state: SyncSpaceState(device: "-"))
            var name: String?, colour: String?, since: Int64 = 0
            pages: while true {
                let page = try await client.records(since: since, space: id)
                try check(start)
                for envelope in page.records where envelope.collection == SyncEngine.profile && envelope.id == engine.profileID && !envelope.deleted {
                    if let nonce = envelope.nonce, let ciphertext = envelope.ciphertext,
                       let plaintext = try? keys.open(.init(nonce: nonce, ciphertext: ciphertext),
                                                      aad: SyncCrypto.recordAAD(space: id, collection: envelope.collection, id: envelope.id)),
                       let payload = try? JSONValue.decode(plaintext), payload["deleted"]?.bool != true {
                        name = payload["name"]?.string
                        colour = payload["colour"]?.string
                    }
                }
                if name != nil || !page.more { break pages }
                guard page.cursor > since else { throw SyncError.badResponse }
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
        try prepareEngine()
        save()
    }

    // MARK: First sync

    /// Downloads the whole space and works out what merging would do, without changing anything (spec 6.3).
    func prepareFirstSync() async throws -> SyncFirstSyncPlan {
        guard let client, client.token != nil, let engine else { throw SessionError.notSignedIn }
        let start = generation
        let envelopes: [SyncAPI.Envelope], cursor: Int64
        (envelopes, cursor) = try await downloadAll(client, space: engine.space, start: start)
        var trial = SyncEngine(space: engine.space, keys: self.engine?.keys ?? engine.keys,
                               state: SyncSpaceState(device: engine.state.clock.device), deviceName: engine.deviceName)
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
        trial.capture(data)
        // A shorter retention in the space drops older local history here (spec 5.6): say how much.
        let cutoff = SyncEngine.retentionCutoff(data.settings)
        let pruned = cutoff.map { cutoff in data.history.filter { localVisits.contains($0.id) && SyncEngine.seconds($0.visited) < cutoff }.count } ?? 0
        var downloads: [String: Int] = [:]
        // Other devices' tabs and extensions are shown or offered, not added.
        for envelope in envelopes where !envelope.deleted && envelope.collection != SyncEngine.tabs && envelope.collection != SyncEngine.extensions {
            downloads[envelope.collection, default: 0] += 1
        }
        return SyncFirstSyncPlan(envelopes: envelopes, cursor: cursor, uploads: trial.waitingCounts(data), downloads: downloads,
                                 skipped: skipped, removedVisits: removedVisits, prunedVisits: pruned,
                                 retentionDays: data.settings.historyRetentionDays != localDays ? data.settings.historyRetentionDays : nil)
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
        var envelopes: [SyncAPI.Envelope] = [], since: Int64 = 0, bytes = 0
        while true {
            let page = try await client.records(since: since, space: space)
            try check(start)
            try await noteBundleRevision(page.bundleRevision)
            try check(start)
            envelopes += page.records
            bytes += page.records.reduce(0) { $0 + ($1.ciphertext?.count ?? 0) }
            guard envelopes.count <= Self.maxRecordsPerSync, bytes <= limits.accountBytes else { throw SyncError.tooMuchData }
            if !page.more { return (envelopes, page.cursor) }
            guard page.cursor > since else { throw SyncError.badResponse }
            since = page.cursor
        }
    }

    // MARK: One at a time

    private var busy = false
    private var waiting: [CheckedContinuation<Void, Never>] = []

    /// Runs syncs, first syncs, passphrase changes and device removals one after another, never interleaved at their
    /// awaits: each of them may change the keys (spec 3.5), and none may write back keys or state another replaced.
    private func exclusive<T>(_ body: () async throws -> T) async throws -> T {
        if busy {
            await withCheckedContinuation { waiting.append($0) }
        } else {
            busy = true
        }
        defer {
            if waiting.isEmpty { busy = false } else { waiting.removeFirst().resume() }
        }
        return try await body()
    }

    /// Merges as planned (against the local data as it is now), then syncs.
    func commitFirstSync(_ plan: SyncFirstSyncPlan) async throws {
        try await exclusive { try await performFirstSync(plan) }
    }

    private func performFirstSync(_ plan: SyncFirstSyncPlan) async throws {
        guard var engine else { throw SessionError.notSignedIn }
        let start = generation
        engine.state = SyncSpaceState(device: engine.state.clock.device)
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
        engine.capture(local.syncData)
        engine.state.cursor = plan.cursor
        engine.state.merged = true
        lastSkipped = skipped
        // Only the state is this merge's: the keys are whatever the session has now (a bundle adopted meanwhile).
        if let current = self.engine?.keys { engine.keys = current }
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

    /// Applies a page of records to the local data. Nothing waits between reading the local data and applying to it,
    /// so nothing the user does meanwhile is lost.
    private func apply(_ records: [SyncEngine.Opened]) -> SyncEngine.ApplyResult? {
        captureLocalChanges()
        guard engine != nil else { return nil }
        var data = local.syncData
        guard let result = engine?.apply(records, to: &data) else { return nil }
        if result.changedLocal {
            local.applySyncData(data)
            engine?.settle(result.accepted, applied: data, actual: local.syncData)
        }
        return result
    }

    /// One sync: local changes, then the server's since the cursor (all of it when the server purged deletions this
    /// device hasn't seen, or it has been away more than 180 days), then uploads.
    @discardableResult
    func sync() async throws -> Report {
        try await exclusive { try await performSync() }
    }

    @discardableResult
    private func performSync() async throws -> Report {
        guard let client, client.token != nil, let space = engine?.space, let state = engine?.state else {
            throw SessionError.notSignedIn
        }
        let start = generation
        var report = Report()
        captureLocalChanges()
        var full = state.lastSync.map { Date().timeIntervalSince($0) > 180 * 86_400 } ?? false
        var since = full ? 0 : state.cursor
        var seen: Set<String> = [], count = 0, bytes = 0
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
            count += page.records.count
            bytes += page.records.reduce(0) { $0 + ($1.ciphertext?.count ?? 0) }
            guard count <= Self.maxRecordsPerSync, bytes <= limits.accountBytes else { throw SyncError.tooMuchData }
            let opened = await open(page.records)
            try check(start)
            guard let result = apply(opened) else { throw SyncError.cancelled }
            report.received += result.applied
            report.skipped += result.skipped
            if full { for envelope in page.records { seen.insert(SyncSpaceState.key(envelope.collection, envelope.id)) } }
            if page.more, page.cursor <= since { throw SyncError.badResponse }
            since = page.cursor
            if !page.more { break }
        }
        // What the server lacks is sent again; nothing here is dropped for it (spec 7.7).
        if full { engine?.reconcile(seen: seen) }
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
        do {
            report.sent = try await upload(client, start: start)
        } catch SyncError.staleBundle {
            // The keys changed while sending (a rotation, spec 3.5): read them again and send what is left.
            try check(start)
            try await refreshBundle()
            report.sent = try await upload(client, start: start)
        }
        try check(start)
        engine?.state.lastSync = Date()
        lastSkipped = report.skipped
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
            let uploaded = payloads.filter { posted.contains($0.id.uuidString.lowercased()) }.map { (id: $0.id, visited: $0.visited) }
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
            throw SyncError.damagedBundle
        }
        try adopt(bundle, revision: wrapped.revision ?? 0)
    }

    /// Opens a bundle from the server: with this account's `masterKey`, with its own revision inside, and no older than
    /// the newest this device has seen (spec 3.2).
    private func openBundle(_ wrapped: SyncAPI.Bundle, masterKey: Data) throws -> SyncBundle {
        if let known = link?.bundleRevision, (wrapped.revision ?? 0) < known { throw SyncError.bundleRollback }
        return try SyncBundle.open(wrapped, masterKey: masterKey)
    }

    /// Keeps a bundle the server has stored as `revision`, and uses its keys from now on.
    private func adopt(_ bundle: SyncBundle, revision: Int64) throws {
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
        let start = generation
        let kdf = try await client.prelogin(username: username)
        guard SyncCrypto.acceptable(memoryKiB: kdf.memory, iterations: kdf.iterations, salt: kdf.salt) else {
            throw SyncCrypto.CryptoError.unsupportedParameters
        }
        let old = try await Self.derive(current, salt: kdf.salt, memory: kdf.memory, iterations: kdf.iterations)
        let wrapped = try await client.bundle()
        try check(start)
        var bundle = try openBundle(wrapped, masterKey: old.masterKey)
        let salt = SyncCrypto.random(SyncCrypto.saltBytes)
        let keys = try await Self.derive(new, salt: salt, memory: SyncCrypto.defaultMemoryKiB, iterations: SyncCrypto.defaultIterations)
        try check(start)
        bundle.startRotation(device: device, now: Self.nowMillis)
        let next = (wrapped.revision ?? 0) + 1
        let revision: Int64
        do {
            revision = try await client.changePassphrase(.init(
                authKey: old.authKey, newAuthKey: keys.authKey,
                kdf: .init(salt: salt, memory: SyncCrypto.defaultMemoryKiB, iterations: SyncCrypto.defaultIterations),
                bundle: try bundle.seal(masterKey: keys.masterKey, revision: next)))
        } catch SyncError.signedOut {
            throw SyncError.wrongPassphrase
        }
        try check(start)
        if revision != next { syncLog.error("The server stored the new key bundle under another revision") }
        secrets?.masterKey = keys.masterKey
        try adopt(bundle, revision: revision)
        do {
            try await finishRotations()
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
        try await client.removeDevice(id)
        try check(start)
        engine?.deleteTabs(ofDevice: id)
        link?.rotationPending = true
        save()
        try await rotateKeys()
    }

    // MARK: Key rotation (spec 3.5)

    private var rotating = false

    nonisolated static var nowMillis: Int64 { Int64((Date().timeIntervalSince1970 * 1000).rounded(.down)) }

    /// Before each sync's uploads: a rotation still to start (a device was removed), or one to finish.
    private func maintainKeys(start: Int) async throws {
        if link?.rotationPending == true {
            try await rotateKeys()
        } else {
            try await finishRotations()
        }
        try check(start)
    }

    /// Step 1, then the rest: every space gets a new data key.
    private func rotateKeys() async throws {
        try await beginRotation()
        try await finishRotations()
    }

    /// Step 1 alone: a fresh `dataKeyNext` for every space, giving up any rotation under way (spec 3.5).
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
            guard bundle.startRotation(device: device, now: Self.nowMillis) else { started = true; break }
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

    /// Steps 2 and 3 for every space this device should finish (its own rotations, or others' that stalled): records
    /// still sealed with the old key are sealed again with the new one, then the new key replaces the old. Safe to
    /// repeat, and to run on two devices at once.
    private func finishRotations() async throws {
        guard !rotating, let client, client.token != nil, let masterKey = secrets?.masterKey, let device = link?.deviceID,
              let known = secrets.flatMap({ try? SyncBundle(plaintext: $0.bundle) }),
              !known.rotationsToFinish(device: device, now: Self.nowMillis).isEmpty else { return }
        rotating = true
        defer { rotating = false }
        let start = generation
        // The server's limits decide which records can be sent again: read them now, not from before a restart.
        let info = try await client.info()
        try check(start)
        limits = info.limits
        /// The key each space's records were sealed again with.
        var done: [String: Data] = [:]
        attempts: for _ in 0..<8 {
            let wrapped = try await client.bundle()
            try check(start)
            let bundle = try openBundle(wrapped, masterKey: masterKey)
            let revision = wrapped.revision ?? 0
            if revision > (link?.bundleRevision ?? 0) { try adopt(bundle, revision: revision) }
            let spaces = bundle.rotationsToFinish(device: device, now: Self.nowMillis)
            guard !spaces.isEmpty else { return }
            let keys = bundle.spaces
            for space in spaces {
                guard let spaceKeys = keys[space], let next = spaceKeys.dataKeyNext, done[space] != next else { continue }
                do {
                    try await reencrypt(space, keys: spaceKeys, bundleRevision: revision, start: start)
                } catch SyncError.staleBundle {
                    continue attempts
                }
                done[space] = next
            }
            var finished = bundle
            for space in spaces { if let next = done[space] { finished.finishRotation(space: space, next: next) } }
            do {
                _ = try await client.putBundle(try finished.seal(masterKey: masterKey, revision: revision + 1))
                try check(start)
                try adopt(finished, revision: revision + 1)
                syncLog.info("Finished rotating the data keys of \(spaces.count, privacy: .public) spaces")
            } catch SyncError.bundleConflict {
                try check(start)
            }
        }
    }

    /// Step 2 for one space: reads every record and sends again, sealed with `dataKeyNext`, each that opens only with
    /// another of the space's keys, on condition nobody wrote it since (`ifCursor`). Records sent again come back
    /// later in the same read, done; so do ones other devices write meanwhile. A record larger than the server now
    /// takes can't be sent again: it is skipped and logged, rather than stopping the rotation for every device.
    private func reencrypt(_ space: String, keys: SyncSpaceKeys, bundleRevision: Int64, start: Int) async throws {
        guard let client, keys.dataKeyNext != nil else { return }
        var since: Int64 = 0, read = 0
        let batchLimit = max(1, limits.batchRecords), byteLimit = limits.batchBytes * 9 / 10, maxRecordBytes = limits.recordBytes
        while true {
            let page = try await client.records(since: since, space: space)
            try check(start)
            // The bundle changed since: what it says now decides what to do.
            guard page.bundleRevision == bundleRevision else { throw SyncError.staleBundle }
            read += page.records.count
            guard read <= Self.maxRecordsPerSync * 4 else { throw SyncError.tooMuchData }
            let records = page.records
            let (again, tooLarge) = await Task.detached(priority: .utility) {
                SyncEngine.reseal(records, space: space, keys: keys, maxRecordBytes: maxRecordBytes)
            }.value
            try check(start)
            if tooLarge > 0 {
                syncLog.error("Key rotation left \(tooLarge, privacy: .public) records larger than the server now takes under the old key")
            }
            var index = 0
            while index < again.count {
                var batch: [SyncAPI.Envelope] = [], bytes = 0
                while index < again.count, batch.count < batchLimit {
                    let size = (again[index].ciphertext?.count ?? 0) * 4 / 3 + 256
                    if !batch.isEmpty, bytes + size > byteLimit { break }
                    batch.append(again[index])
                    bytes += size
                    index += 1
                }
                _ = try await client.post(batch, bundleRevision: bundleRevision)
                try check(start)
            }
            if !page.more { return }
            guard page.cursor > since else { throw SyncError.badResponse }
            since = page.cursor
        }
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

    var otherDevices: [SyncRemoteDevice] { engine?.otherDevices() ?? [] }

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
    func turnOff() async {
        generation += 1
        let client = self.client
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
        if let client, client.token != nil {
            if let tabs { _ = try? await client.post([tabs], bundleRevision: revision) }
            try? await client.signOut()
        }
    }
}
