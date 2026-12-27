import CryptoKit
import Foundation

/// Saker Sync's keys and encryption (saker-sync-server: docs/sync/saker-sync-v1.md, sections 3, 5.4 and 6.1). Nothing here touches the
/// network, the Keychain or the profile, so it is checked directly against the spec's test vectors.
enum SyncCrypto {
    static let bundleAAD = Data("saker-sync v1 bundle".utf8)
    /// Parameters for new accounts and passphrase changes (section 3.1).
    static let defaultMemoryKiB = 65_536
    static let defaultIterations = 3
    static let saltBytes = 16
    static let minimumPassphraseLength = 12

    enum CryptoError: Error, Equatable, LocalizedError {
        case unsupportedParameters, argon2(Int32), damaged

        var errorDescription: String? {
            switch self {
            case .unsupportedParameters: "The server asked for key parameters Saker doesn't accept."
            case .argon2(let code): "The passphrase could not be processed (Argon2 error \(code))."
            case .damaged: "The data could not be decrypted."
            }
        }
    }

    struct Keys: Sendable, Equatable {
        var masterKey: Data
        var authKey: Data
    }

    /// Section 3.1: what Saker accepts from a server. Nothing weaker than the defaults, so a hostile server can't make
    /// guessing the passphrase cheaper, and a salt of exactly 16 bytes, so it can't hand every account one short salt.
    static func acceptable(memoryKiB: Int, iterations: Int, salt: Data) -> Bool {
        (defaultMemoryKiB...1_048_576).contains(memoryKiB) && (defaultIterations...10).contains(iterations) && salt.count == saltBytes
    }

    /// Argon2id of the NFC passphrase, then HKDF-SHA256 to `masterKey` and `authKey`. Slow on purpose (about a
    /// second); call it off the main thread.
    static func deriveKeys(passphrase: String, salt: Data, memoryKiB: Int, iterations: Int) throws -> Keys {
        let stretched = try stretch(passphrase: passphrase, salt: salt, memoryKiB: memoryKiB, iterations: iterations)
        return Keys(masterKey: hkdf(stretched, info: "saker-sync v1 master"), authKey: hkdf(stretched, info: "saker-sync v1 auth"))
    }

    // MARK: Version 2 (saker-sync-v2.md, sections 3.1 and 7.3)

    static let bundleAAD2 = Data("saker-sync v2 bundle".utf8)

    /// `signingKey` is a P-256 private key. It proves the passphrase without sending anything a server could use elsewhere,
    /// and is never stored.
    struct Keys2: Sendable {
        var masterKey: Data
        var signingKey: P256.Signing.PrivateKey
        var publicKey: Data { signingKey.publicKey.x963Representation }
    }

    /// The username goes into the salt, so a server can't prepare guesses for all its accounts at once.
    static func deriveKeys2(username: String, passphrase: String, salt: Data, memoryKiB: Int, iterations: Int) throws -> Keys2 {
        guard acceptable(memoryKiB: memoryKiB, iterations: iterations, salt: salt) else { throw CryptoError.unsupportedParameters }
        let own = hkdf(salt, info: "saker-sync v2 salt|" + username.lowercased(), count: 16)
        let stretched = try stretch(passphrase: passphrase, salt: own, memoryKiB: memoryKiB, iterations: iterations)
        var signing: P256.Signing.PrivateKey?, n = 0
        while signing == nil {
            signing = try? P256.Signing.PrivateKey(rawRepresentation: hkdf(stretched, info: "saker-sync v2 sign|\(n)"))
            n += 1
        }
        return Keys2(masterKey: hkdf(stretched, info: "saker-sync v2 master"), signingKey: signing!)
    }

    /// What a proof signs: each field after its length as 4 big-endian bytes.
    static func proofMessage(purpose: String, username: String, host: String, spki: Data, challenge: Data, detail: Data) -> Data {
        var message = Data()
        for field in [Data("saker-sync v2 proof".utf8), Data(purpose.utf8), Data(username.lowercased().utf8), Data(host.utf8), spki, challenge, detail] {
            withUnsafeBytes(of: UInt32(field.count).bigEndian) { message.append(contentsOf: $0) }
            message += field
        }
        return message
    }

    /// The first 16 bytes of a payload's SHA-256, to recognise it again (section 3.5).
    static func shortDigest(_ data: Data) -> Data { Data(SHA256.hash(data: data).prefix(16)) }

    static func stretch(passphrase: String, salt: Data, memoryKiB: Int, iterations: Int) throws -> Data {
        guard acceptable(memoryKiB: memoryKiB, iterations: iterations, salt: salt) else { throw CryptoError.unsupportedParameters }
        let password = Array(passphrase.precomposedStringWithCanonicalMapping.utf8)
        let saltBytes = Array(salt)
        var output = [UInt8](repeating: 0, count: 32)
        let result = argon2id_hash_raw(UInt32(iterations), UInt32(memoryKiB), 1, password, password.count,
                                       saltBytes, saltBytes.count, &output, output.count)
        guard result == 0 else { throw CryptoError.argon2(result) }
        return Data(output)
    }

    static func hkdf(_ ikm: Data, info: String, count: Int = 32) -> Data {
        let key = HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: ikm), salt: Data(), info: Data(info.utf8),
                                         outputByteCount: count)
        return key.withUnsafeBytes { Data($0) }
    }

    static func random(_ count: Int) -> Data {
        var data = Data(count: count)
        let status = data.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, count, $0.baseAddress!) }
        precondition(status == errSecSuccess, "The system random generator failed")
        return data
    }

    // MARK: AES-256-GCM

    struct Sealed: Equatable, Sendable {
        var nonce: Data
        /// Includes the 16-byte tag at the end.
        var ciphertext: Data
    }

    static func seal(_ plaintext: Data, key: Data, aad: Data, nonce: Data = random(12)) throws -> Sealed {
        let box = try AES.GCM.seal(plaintext, using: SymmetricKey(data: key), nonce: try AES.GCM.Nonce(data: nonce),
                                   authenticating: aad)
        return Sealed(nonce: Data(nonce), ciphertext: Data(box.ciphertext) + Data(box.tag))
    }

    static func open(_ sealed: Sealed, key: Data, aad: Data) throws -> Data {
        guard key.count == 32, sealed.nonce.count == 12, sealed.ciphertext.count >= 16 else { throw CryptoError.damaged }
        do {
            let box = try AES.GCM.SealedBox(nonce: try AES.GCM.Nonce(data: sealed.nonce),
                                            ciphertext: sealed.ciphertext.dropLast(16), tag: sealed.ciphertext.suffix(16))
            return try AES.GCM.open(box, using: SymmetricKey(data: key), authenticating: aad)
        } catch {
            throw CryptoError.damaged
        }
    }

    /// Section 3.3: binds a payload to its space, collection and id.
    static func recordAAD(space: String, collection: String, id: String) -> Data {
        Data("saker-sync v1|\(space)|\(collection)|\(id)".utf8)
    }

    // MARK: Record ids

    /// Section 3.4: `base32-lowercase-nopad(HMAC-SHA256(idKey, collection + "\n" + naturalKey))[0..26]`.
    static func recordID(idKey: Data, collection: String, naturalKey: String) -> String {
        let mac = HMAC<SHA256>.authenticationCode(for: Data((collection + "\n" + naturalKey).utf8), using: SymmetricKey(data: idKey))
        return String(base32(Data(mac)).prefix(26))
    }

    /// RFC 4648 base32, lower case, without padding.
    static func base32(_ data: Data) -> String {
        let alphabet = Array("abcdefghijklmnopqrstuvwxyz234567")
        var output = "", buffer = 0, bits = 0
        for byte in data {
            buffer = (buffer << 8) | Int(byte)
            bits += 8
            while bits >= 5 {
                output.append(alphabet[(buffer >> (bits - 5)) & 31])
                bits -= 5
            }
        }
        if bits > 0 { output.append(alphabet[(buffer << (5 - bits)) & 31]) }
        return output
    }

    /// Section 5.4: scheme and host in lower case, default port and fragment removed, an empty path becomes "/";
    /// the path and query are otherwise kept byte for byte. Nil for anything but http(s) with a host.
    static func normalisedURL(_ text: String) -> String? {
        guard let schemeEnd = text.range(of: "://") else { return nil }
        let scheme = text[..<schemeEnd.lowerBound].lowercased()
        guard scheme == "http" || scheme == "https" else { return nil }
        var rest = text[schemeEnd.upperBound...]
        if let hash = rest.firstIndex(of: "#") { rest = rest[..<hash] }
        let authorityEnd = rest.firstIndex { $0 == "/" || $0 == "?" } ?? rest.endIndex
        var authority = String(rest[..<authorityEnd])
        var tail = String(rest[authorityEnd...])
        if let at = authority.lastIndex(of: "@") { authority = String(authority[authority.index(after: at)...]) }
        var host = authority, port: String?
        if let colon = authority.lastIndex(of: ":"), !authority[colon...].contains("]") {
            host = String(authority[..<colon])
            port = String(authority[authority.index(after: colon)...])
        }
        host = host.lowercased()
        guard !host.isEmpty else { return nil }
        if let p = port, p.isEmpty || (scheme == "http" && p == "80") || (scheme == "https" && p == "443") { port = nil }
        if !tail.hasPrefix("/") { tail = "/" + tail }
        return scheme + "://" + host + (port.map { ":" + $0 } ?? "") + tail
    }
}

// MARK: Hybrid logical clock

/// Section 6.1: `"<ms since 1970, 13 digits>-<counter, 4 digits>-<device id>"`, compared as strings.
struct SyncClock: Codable, Equatable, Sendable {
    struct Stamp: Equatable, Sendable {
        var millis: Int64
        var counter: Int
        var device: String

        var text: String {
            String(format: "%013lld-%04d-", millis, counter) + device
        }

        init(millis: Int64, counter: Int, device: String) {
            self.millis = millis
            self.counter = counter
            self.device = device
        }

        /// Nil unless the text has the stamp's exact shape.
        init?(_ text: String) {
            let parts = text.split(separator: "-", maxSplits: 2, omittingEmptySubsequences: false)
            guard parts.count == 3, parts[0].count == 13, parts[1].count == 4,
                  parts[0].allSatisfy(\.isASCII), parts[0].allSatisfy(\.isNumber), parts[1].allSatisfy(\.isASCII),
                  parts[1].allSatisfy(\.isNumber), let millis = Int64(parts[0]), let counter = Int(parts[1]),
                  !parts[2].isEmpty, parts[2].count <= 64 else { return nil }
            self.init(millis: millis, counter: counter, device: String(parts[2]))
        }
    }

    /// How far ahead of this device's clock another device's stamp may be. A later one would win every merge for good.
    static let tolerance: Int64 = 86_400_000
    static func currentMillis() -> Int64 { Int64((Date().timeIntervalSince1970 * 1000).rounded(.down)) }

    /// Whether a stamp is so far in the future that no device with a working clock made it.
    static func isTooFarAhead(_ stamp: String, now: Int64 = currentMillis()) -> Bool {
        Stamp(stamp).map { $0.millis > now + tolerance } ?? false
    }

    /// The last stamp made or seen.
    var last: String?
    var device: String

    init(device: String, last: String? = nil) {
        self.device = device
        self.last = last
    }

    /// A stamp for a local change at `now` (milliseconds since 1970).
    mutating func tick(now: Int64 = currentMillis()) -> String {
        // A last stamp from the far future (kept by an earlier version) is not carried on.
        let previous = last.flatMap(Stamp.init).flatMap { $0.millis > now + Self.tolerance ? nil : $0 }
        var next: Stamp
        if let previous, now <= previous.millis {
            next = Stamp(millis: previous.millis, counter: previous.counter + 1, device: device)
            if next.counter > 9999 { next = Stamp(millis: previous.millis + 1, counter: 0, device: device) }
        } else {
            next = Stamp(millis: now, counter: 0, device: device)
        }
        last = next.text
        return next.text
    }

    /// Before applying a received record.
    mutating func receive(_ stamp: String) {
        // One from the far future would be carried on into every later stamp.
        guard Stamp(stamp) != nil, !Self.isTooFarAhead(stamp) else { return }
        if last.map({ stamp > $0 }) ?? true { last = stamp }
    }
}
