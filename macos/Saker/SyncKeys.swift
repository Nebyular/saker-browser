import Foundation
import Security
import Synchronization

/// The account's key bundle (spec 3.2): a data key and an id key per space, wrapped by `masterKey`, with its own
/// revision inside so a server can't pass an old bundle off as new. During a key rotation (spec 3.5) a space also has
/// `dataKeyNext` and `rotation`. Fields Saker doesn't know are kept when it is rewritten.
struct SyncBundle: Equatable, Sendable {
    private(set) var object: [String: JSONValue]

    init() { object = ["v": .int(1), "spaces": .object([:])] }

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
            result[id] = SyncSpaceKeys(dataKey: data, idKey: idKey, dataKeyNext: next, dataKeysOld: old)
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

    /// Step 1: a fresh random `dataKeyNext` for every space, and this device as the one rotating. A rotation still
    /// under way is given up, never reused: whoever it was meant to keep out (a device removed since, or anyone with
    /// the old passphrase) may have seen its key. Its key moves to `dataKeysOld`, so records already sealed with it
    /// stay readable until step 2 seals them again with the fresh key. Returns whether there was anything to rotate.
    @discardableResult
    mutating func startRotation(device: String, now: Int64) -> Bool {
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
                entry["rotation"] = .object(["device": .string(device), "started": .int(now)])
                spaces[id] = .object(entry)
            }
        }
        return true
    }

    /// Spaces with a rotation this device should finish now: one it started, or another device's that has waited
    /// longer than `rotationTakeover` (or says nothing of who started it).
    func rotationsToFinish(device: String, now: Int64) -> [String] {
        let keys = spaces
        return (object["spaces"]?.object ?? [:]).compactMap { id, entry in
            guard keys[id]?.dataKeyNext != nil else { return nil }
            let rotation = entry["rotation"]
            if rotation?["device"]?.string == device { return id }
            guard let started = rotation?["started"]?.int else { return id }
            return now - started >= Self.rotationTakeover ? id : nil
        }.sorted()
    }

    var isRotating: Bool { spaces.values.contains { $0.dataKeyNext != nil } }

    /// Step 3: the space's `dataKeyNext` becomes its `dataKey`, if it is still `next` (the key its records were
    /// re-encrypted with). Returns whether it changed.
    @discardableResult
    mutating func finishRotation(space id: String, next: Data) -> Bool {
        guard spaces[id]?.dataKeyNext == next else { return false }
        updateSpaces { spaces in
            guard var entry = spaces[id]?.object else { return }
            entry["dataKey"] = .string(next.base64EncodedString())
            entry["dataKeyNext"] = nil
            entry["dataKeysOld"] = nil
            entry["rotation"] = nil
            spaces[id] = .object(entry)
        }
        return true
    }

    // MARK: Wrapping

    /// Opens a bundle from the server. Its inner revision must be the one stored beside it (spec 3.2).
    static func open(_ wrapped: SyncAPI.Bundle, masterKey: Data) throws -> SyncBundle {
        let plaintext: Data
        do {
            plaintext = try SyncCrypto.open(.init(nonce: wrapped.nonce, ciphertext: wrapped.ciphertext), key: masterKey, aad: SyncCrypto.bundleAAD)
        } catch {
            throw SyncError.wrongPassphrase
        }
        let bundle = try SyncBundle(plaintext: plaintext)
        guard let inner = bundle.revision else {
            syncLog.error("Refused a key bundle without its revision inside")
            throw SyncError.bundleOutdated
        }
        guard inner == wrapped.revision else {
            syncLog.error("Refused a key bundle whose revision doesn't match the one inside it")
            throw SyncError.bundleMismatch
        }
        return bundle
    }

    /// Seals the bundle as `revision`, which is written inside it too.
    mutating func seal(masterKey: Data, revision: Int64) throws -> SyncAPI.Bundle {
        object["revision"] = .int(revision)
        let sealed = try SyncCrypto.seal(plaintext, key: masterKey, aad: SyncCrypto.bundleAAD)
        return SyncAPI.Bundle(nonce: sealed.nonce, ciphertext: sealed.ciphertext, revision: revision)
    }
}

/// What a signed-in profile keeps secret (spec 8): the session token, `masterKey` and the decrypted bundle. Never
/// the passphrase.
struct SyncSecrets: Codable, Equatable, Sendable {
    var token: String?
    var masterKey: Data
    var bundle: Data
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
