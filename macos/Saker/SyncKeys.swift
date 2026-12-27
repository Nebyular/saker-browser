import Foundation
import Security
import Synchronization

/// The account's key bundle (spec 3.2): a data key and an id key per space, wrapped by `masterKey`, with its own
/// revision inside so a server can't pass an old bundle off as new. During a key rotation (spec 3.5) a space also has
/// `dataKeyNext` and `rotation`. Fields Saker doesn't know are kept when it is rewritten.
struct SyncBundle: Equatable, Sendable {
    private(set) var object: [String: JSONValue]

    init() { object = ["v": .int(2), "spaces": .object([:])] }

    /// The account's version of the protocol, which the bundle is wrapped for (version 2, section 3.2).
    var version: Int { object["v"]?.int == 2 ? 2 : 1 }

    init(plaintext: Data) throws {
        guard let object = (try? JSONValue.decode(plaintext))?.object, object["spaces"]?.object != nil else {
            throw SyncError.damagedBundle
        }
        self.object = object
    }

    var plaintext: Data { JSONValue.object(object).canonicalData }

    /// The revision written inside the encrypted bundle.
    var revision: Int64? { object["revision"]?.int }

    /// Another device that started a rotation and didn't finish it is taken over after this long (spec 3.5).
    static let rotationTakeover: Int64 = 15 * 60 * 1000

    var spaces: [String: SyncSpaceKeys] {
        var result: [String: SyncSpaceKeys] = [:]
        for (id, entry) in object["spaces"]?.object ?? [:] {
            guard let data = Self.key(entry["dataKey"]), let idKey = Self.key(entry["idKey"]) else { continue }
            var next: Data?
            if let value = entry["dataKeyNext"] {
                // A space whose next key is unreadable can't be used safely: records may already be sealed with it.
                guard let key = Self.key(value) else { continue }
                next = key
            }
            // Keys of rotations given up for a fresh one: records may still be sealed with them (spec 3.5).
            var old: [Data] = []
            if let value = entry["dataKeysOld"] {
                guard let list = value.array, list.count <= Self.maxOldKeys else { continue }
                let keys = list.compactMap(Self.key)
                guard keys.count == list.count else { continue }
                old = keys
            }
            var idNext: Data?
            if version == 2 {
                // Both or neither (version 2, section 3.2): records sealed with the one have ids from the other.
                idNext = Self.key(entry["idKeyNext"])
                guard (next == nil) == (idNext == nil), (entry["idKeyNext"] == nil) == (idNext == nil) else { continue }
            }
            result[id] = SyncSpaceKeys(dataKey: data, idKey: idKey, dataKeyNext: next, dataKeysOld: old, idKeyNext: idNext, version: version)
        }
        return result
    }

    private static func key(_ value: JSONValue?) -> Data? {
        guard let data = value?.string.flatMap({ Data(base64Encoded: $0) }), data.count == 32 else { return nil }
        return data
    }

    private mutating func updateSpaces(_ change: (inout [String: JSONValue]) -> Void) {
        var spaces = object["spaces"]?.object ?? [:]
        change(&spaces)
        object["spaces"] = .object(spaces)
    }

    /// Adds a space with new random keys and returns its id.
    mutating func addSpace() -> String {
        let id = UUID().uuidString.lowercased()
        updateSpaces { $0[id] = .object(["dataKey": .string(SyncCrypto.random(32).base64EncodedString()),
                                          "idKey": .string(SyncCrypto.random(32).base64EncodedString())]) }
        return id
    }

    mutating func removeSpace(_ id: String) {
        updateSpaces { $0[id] = nil }
    }

    // MARK: Key rotation (spec 3.5)

    /// The most keys of given-up rotations a space keeps; a rotation is given up only when another starts.
    static let maxOldKeys = 16

    /// Step 1: a fresh random `dataKeyNext` and `idKeyNext` for every space. This device is named only for the space it is
    /// linked to: the others go on with theirs at once. A rotation still under way is given up, never reused: whoever it was
    /// meant to keep out (a device removed since, or anyone with the old passphrase) may have seen its keys. Its data key
    /// moves to `dataKeysOld`, so step 2 can still tell records sealed with it. Returns whether there was anything to rotate.
    @discardableResult
    mutating func startRotation(device: String, linked: String?, now: Int64) -> Bool {
        let keys = spaces
        guard !keys.isEmpty else { return false }
        updateSpaces { spaces in
            for (id, current) in keys {
                guard var entry = spaces[id]?.object else { continue }
                if let pending = current.dataKeyNext {
                    var old = current.dataKeysOld.filter { $0 != pending } + [pending]
                    if old.count > Self.maxOldKeys { old.removeFirst(old.count - Self.maxOldKeys) }
                    entry["dataKeysOld"] = .array(old.map { .string($0.base64EncodedString()) })
                }
                entry["dataKeyNext"] = .string(SyncCrypto.random(32).base64EncodedString())
                entry["idKeyNext"] = .string(SyncCrypto.random(32).base64EncodedString())
                entry["rotation"] = .object(id == linked ? ["device": .string(device), "started": .int(now)] : ["started": .int(now)])
                spaces[id] = .object(entry)
            }
        }
        return true
    }

    /// A device that had been away for longer than `rotationAway` before the rotation started waits this long: it may have
    /// missed much, so others go first.
    static let rotationPatience: Int64 = 24 * 60 * 60 * 1000, rotationAway: Int64 = 24 * 60 * 60 * 1000

    /// Whether this device finishes the space's rotation now: one it started, one that names no device, or another device's
    /// that has waited longer than `rotationTakeover` (or gives an impossible time, which would otherwise never be old
    /// enough). `lastSettled` is when this device last completed a sync with no rotation under way.
    func shouldFinishRotation(of space: String, device: String, lastSettled: Int64?, now: Int64) -> Bool {
        guard spaces[space]?.dataKeyNext != nil else { return false }
        let rotation = object["spaces"]?[space]?["rotation"]
        let named = rotation?["device"]?.string
        if named == device { return true }
        guard let started = rotation?["started"]?.int, started > 0, started <= now + Self.rotationTakeover else { return true }
        if started - (lastSettled ?? 0) > Self.rotationAway { return now - started >= Self.rotationPatience }
        return named == nil || now - started >= Self.rotationTakeover
    }

    /// When the space's rotation started; nil without one.
    func rotationStarted(_ space: String) -> Int64? {
        spaces[space]?.dataKeyNext == nil ? nil : object["spaces"]?[space]?["rotation"]?["started"]?.int ?? 0
    }

    /// Moves a version 1 bundle to version 2 (section 9): the caller starts a rotation for every space in it. One that
    /// version 1 left unfinished changed only the data key, which version 2 doesn't take: that key is kept for opening.
    mutating func moveToVersion2() {
        let pending = spaces.compactMapValues { keys in keys.idKeyNext == nil ? keys.dataKeyNext.map { (old: keys.dataKeysOld, key: $0) } : nil }
        object["v"] = .int(2)
        updateSpaces { spaces in
            for (id, keys) in pending {
                guard var entry = spaces[id]?.object else { continue }
                let old = (keys.old.filter { $0 != keys.key } + [keys.key]).suffix(Self.maxOldKeys)
                entry["dataKeysOld"] = .array(old.map { .string($0.base64EncodedString()) })
                entry["dataKeyNext"] = nil
                entry["rotation"] = nil
                spaces[id] = .object(entry)
            }
        }
    }

    /// Step 3: the space's `dataKeyNext` becomes its `dataKey`, if it is still `next` (the key its records were
    /// re-encrypted with). Returns whether it changed.
    @discardableResult
    mutating func finishRotation(space id: String, next: Data) -> Bool {
        guard spaces[id]?.dataKeyNext == next else { return false }
        updateSpaces { spaces in
            guard var entry = spaces[id]?.object else { return }
            entry["dataKey"] = .string(next.base64EncodedString())
            entry["idKey"] = entry["idKeyNext"] ?? entry["idKey"]
            entry["dataKeyNext"] = nil
            entry["idKeyNext"] = nil
            entry["dataKeysOld"] = nil
            entry["rotation"] = nil
            spaces[id] = .object(entry)
        }
        return true
    }

    // MARK: Wrapping

    /// Opens a bundle from the server. Its inner revision must be the one stored beside it (spec 3.2).
    static func open(_ wrapped: SyncAPI.Bundle, masterKey: Data, version: Int) throws -> SyncBundle {
        let plaintext: Data
        do {
            plaintext = try SyncCrypto.open(.init(nonce: wrapped.nonce, ciphertext: wrapped.ciphertext), key: masterKey,
                                            aad: version == 2 ? SyncCrypto.bundleAAD2 : SyncCrypto.bundleAAD)
        } catch {
            throw SyncError.wrongPassphrase
        }
        let bundle = try SyncBundle(plaintext: plaintext)
        guard bundle.version == version else { throw SyncError.damagedBundle }
        guard let inner = bundle.revision else {
            syncLog.error("Refused a key bundle without its revision inside")
            throw SyncError.bundleOutdated
        }
        guard inner == wrapped.revision else {
            syncLog.error("Refused a key bundle whose revision doesn't match the one inside it")
            throw SyncError.bundleMismatch
        }
        // Revisions count up from 1; one no account reaches would overflow when the next is written.
        guard (1..<1 << 53).contains(inner) else { throw SyncError.damagedBundle }
        return bundle
    }

    /// Seals the bundle as `revision`, which is written inside it too.
    mutating func seal(masterKey: Data, revision: Int64) throws -> SyncAPI.Bundle {
        object["revision"] = .int(revision)
        let sealed = try SyncCrypto.seal(plaintext, key: masterKey, aad: version == 2 ? SyncCrypto.bundleAAD2 : SyncCrypto.bundleAAD)
        return SyncAPI.Bundle(nonce: sealed.nonce, ciphertext: sealed.ciphertext, revision: revision)
    }
}

/// What a signed-in profile keeps secret (spec 8): the session token, `masterKey` and the decrypted bundle. Never
/// the passphrase.
struct SyncSecrets: Codable, Equatable, Sendable {
    var token: String?
    var masterKey: Data
    var bundle: Data
    /// Encrypts saved addresses in the state file (section 3.5, step 4: nothing kept may depend on `idKey`). Nil before
    /// version 2, which used a key made from `idKey`.
    var localKey: Data?
    /// The space's earlier id keys, newest first: for finding what an old id stood for.
    var oldIDKeys: [Data]?
    /// A new passphrase's key and salt, from before they are sent until the server's answer: without an answer, the
    /// next bundle shows which passphrase counts.
    var next: Next?
    struct Next: Codable, Equatable, Sendable { var masterKey: Data; var salt: Data }
}

/// Where `SyncSecrets` are kept. The app uses the login Keychain; tests use memory, so they never touch the user's
/// Keychain.
protocol SyncSecretStore: AnyObject, Sendable {
    func load(_ account: String) throws -> SyncSecrets?
    func save(_ secrets: SyncSecrets, _ account: String) throws
    func delete(_ account: String)
}

/// One generic password per profile in the login Keychain, on this Mac only. Read only when sync is used.
final class KeychainSyncSecretStore: SyncSecretStore {
    /// "io.github.nebyular.saker.sync" for Saker itself; a build with another bundle ID (a test copy) gets its own item.
    static let service = (Bundle.main.bundleIdentifier ?? "io.github.nebyular.saker") + ".sync"

    func load(_ account: String) throws -> SyncSecrets? {
        let query: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service, kSecAttrAccount: account,
                                      kSecReturnData: true, kSecMatchLimit: kSecMatchLimitOne]
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = item as? Data else {
            throw KeychainError(message: "The Keychain did not give Saker its sync keys (\(status)).")
        }
        return try JSONDecoder().decode(SyncSecrets.self, from: data)
    }

    func save(_ secrets: SyncSecrets, _ account: String) throws {
        let data = try JSONEncoder().encode(secrets)
        let match: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service, kSecAttrAccount: account]
        let updated = SecItemUpdate(match as CFDictionary, [kSecValueData: data] as CFDictionary)
        if updated == errSecSuccess { return }
        guard updated == errSecItemNotFound else { throw KeychainError(message: "The Keychain did not store the sync keys (\(updated)).") }
        var add = match
        add[kSecAttrAccessible] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        add[kSecAttrLabel] = "Saker Sync"
        add[kSecValueData] = data
        let added = SecItemAdd(add as CFDictionary, nil)
        guard added == errSecSuccess else { throw KeychainError(message: "The Keychain did not store the sync keys (\(added)).") }
    }

    func delete(_ account: String) {
        let match: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service, kSecAttrAccount: account]
        SecItemDelete(match as CFDictionary)
    }

    struct KeychainError: LocalizedError { let message: String; var errorDescription: String? { message } }
}

/// For tests and previews: nothing leaves the process.
final class MemorySyncSecretStore: SyncSecretStore {
    private let items = Mutex<[String: SyncSecrets]>([:])

    func load(_ account: String) throws -> SyncSecrets? { items.withLock { $0[account] } }
    func save(_ secrets: SyncSecrets, _ account: String) throws { items.withLock { $0[account] = secrets } }
    func delete(_ account: String) { _ = items.withLock { $0.removeValue(forKey: account) } }
}
