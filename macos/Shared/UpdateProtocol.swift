import CryptoKit
import Foundation
import Security

// Saker for macOS's update protocol, with the Windows guarantees (windows/fluent/GitHubUpdateProtocol.cs): GitHub only
// locates releases; the signed manifest is the authority for the version, channel, tag, product, repository,
// architecture, expiry and the disk image's digest. Shared by Saker, its updater helper and the release tools.
enum UpdateProtocol {
    static let repository = "Nebyular/saker-browser"
    static let manifestAsset = "Saker-update-macos-arm64.json"
    static let diskImageAsset = "Saker-macos-arm64.dmg"
    static let platform = "macos"
    static let architecture = "arm64"
    /// The first public macOS build.
    static let minimumVersion = Version(0, 1, 0)

    struct Failure: LocalizedError, Equatable {
        let message: String
        init(_ message: String) { self.message = message }
        var errorDescription: String? { message }
    }

    static func need(_ condition: Bool, _ message: String) throws {
        if !condition { throw Failure(message) }
    }

    // MARK: Versions

    /// Three-part versions only, as Windows requires ("0.1.0", "12.3.45").
    struct Version: Comparable, Hashable, CustomStringConvertible, Sendable {
        let major: Int, minor: Int, patch: Int
        init(_ major: Int, _ minor: Int, _ patch: Int) { (self.major, self.minor, self.patch) = (major, minor, patch) }

        init(parsing text: String) throws {
            let parts = text.split(separator: ".", omittingEmptySubsequences: false)
            try need(parts.count == 3 && parts.allSatisfy { part in
                !part.isEmpty && part.count <= 5 && part.allSatisfy(\.isASCII) && part.allSatisfy(\.isNumber) && (part == "0" || part.first != "0")
            }, "Three-part update version required.")
            self.init(Int(parts[0])!, Int(parts[1])!, Int(parts[2])!)
        }

        var description: String { "\(major).\(minor).\(patch)" }
        static func < (a: Version, b: Version) -> Bool { (a.major, a.minor, a.patch) < (b.major, b.minor, b.patch) }
    }

    static func tag(for version: Version, channel: String) -> String {
        (channel == "release" ? "macos-v" : "macos-dev-v") + version.description
    }

    static func checkChannel(_ channel: String) throws -> String {
        try need(channel == "release" || channel == "development", "Unknown update channel.")
        return channel
    }

    // MARK: Strict JSON

    /// Parses JSON with a size limit, UTF-8 only, at most 16 levels deep and no repeated keys in any object.
    static func object(_ data: Data, limit: Int) throws -> [String: Any] {
        try need(!data.isEmpty && data.count <= limit, "Update metadata exceeds its limit.")
        try need(String(data: data, encoding: .utf8) != nil, "Update metadata is not UTF-8.")
        try JSONShape.check(data)
        guard let value = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw Failure("Update object required.") }
        return value
    }

    /// Exactly these fields, no more and no fewer.
    static func fields(_ value: [String: Any], _ expected: Set<String>) throws {
        try need(Set(value.keys) == expected && value.count == expected.count, "Update fields differ.")
    }

    static func text(_ value: [String: Any], _ name: String, max: Int) throws -> String {
        guard let text = value[name] as? String else { throw Failure("Required update text missing.") }
        try need(text.count <= max, "Update text exceeds its limit.")
        return text
    }

    static func integer(_ value: [String: Any], _ name: String) throws -> Int {
        guard let number = value[name] as? NSNumber, CFGetTypeID(number) == CFNumberGetTypeID(),
              let exact = Int(exactly: number.doubleValue) else { throw Failure("Required update number missing.") }
        return exact
    }

    static func digest(_ text: String) throws -> String {
        try need(text.count == 64 && text.allSatisfy { $0.isHexDigit && !$0.isUppercase }, "Canonical update digest required.")
        return text
    }

    static func hex(_ data: some Sequence<UInt8>) -> String { data.map { String(format: "%02x", $0) }.joined() }

    // MARK: Trust

    struct Key: Equatable, Sendable {
        let keyID: String
        let spki: Data
        let role: String
    }

    struct Trust: Sendable {
        let keys: [Key]
        let installedChannel: String
        let profileSchema: Int
        let engineCompatibility: String
    }

    /// The trust file shipped in Saker (Resources/SakerUpdates.json): schema 3, a primary and an optional backup key.
    static func readTrust(_ data: Data) throws -> Trust {
        let value = try object(data, limit: 16384)
        try fields(value, ["schemaVersion", "repository", "keys", "installedChannel", "profileSchema", "engineCompatibility"])
        try need(try integer(value, "schemaVersion") == 3 && (try text(value, "repository", max: 80)) == repository,
                 "Update configuration identity differs.")
        guard let list = value["keys"] as? [[String: Any]], list.count == 1 || list.count == 2 else { throw Failure("Update trust keys differ.") }
        let keys = try list.map { entry -> Key in
            try fields(entry, ["keyId", "signingSpkiBase64", "role"])
            let keyID = try digest(try text(entry, "keyId", max: 64))
            guard let spki = Data(base64Encoded: try text(entry, "signingSpkiBase64", max: 4096)) else { throw Failure("Update trust key differs.") }
            try need(hex(SHA256.hash(data: spki)) == keyID, "Update trust key differs.")
            _ = try RSAKey.publicKey(spki: spki)
            return Key(keyID: keyID, spki: spki, role: try text(entry, "role", max: 16))
        }
        try need(keys.allSatisfy { $0.role == "primary" || $0.role == "backup" } && keys.filter { $0.role == "primary" }.count == 1
                 && Set(keys.map(\.role)).count == keys.count && Set(keys.map(\.keyID)).count == keys.count, "Update trust keys differ.")
        let schema = try integer(value, "profileSchema")
        try need(schema > 0 && schema <= 10000, "Invalid installed profile schema.")
        return Trust(keys: keys, installedChannel: try checkChannel(try text(value, "installedChannel", max: 16)), profileSchema: schema,
                     engineCompatibility: try compatibility(try text(value, "engineCompatibility", max: 128)))
    }

    static func compatibility(_ text: String) throws -> String {
        let allowed = Set("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-")
        try need(!text.isEmpty && text.count <= 128 && text.allSatisfy(allowed.contains) && (text.first!.isLetter || text.first!.isNumber),
                 "Invalid engine compatibility identity.")
        return text
    }

    // MARK: Signed manifests

    struct Artifact: Equatable, Sendable {
        let assetName: String
        let sha256: String
        let bytes: Int
    }

    struct Release: Equatable, Sendable {
        let version: Version
        let notes: String
        let published: Date
        let expires: Date
        let minimumSystemVersion: String
        let diskImage: Artifact
        let envelope: Data
        let channel: String
        let tag: String
        let profileSchema: Int
        let engineCompatibility: String
        let keyID: String

        /// Equal apart from the envelope and signing key (RSA-PSS signatures are randomised; any trusted key may sign).
        func sameContent(as other: Release) -> Bool {
            version == other.version && notes == other.notes && published == other.published && expires == other.expires
                && minimumSystemVersion == other.minimumSystemVersion && diskImage == other.diskImage && channel == other.channel
                && tag == other.tag && profileSchema == other.profileSchema && engineCompatibility == other.engineCompatibility
        }
    }

    static let payloadFields: Set<String> = ["schemaVersion", "product", "platform", "repository", "channel", "tag", "version", "architecture",
                                             "minimumSystemVersion", "publishedUtc", "expiresUtc", "releaseNotes", "profileSchema",
                                             "engineCompatibility", "diskImage"]

    /// Verifies an envelope `{schemaVersion, keyId, payload, signature}` against the trust and returns its release.
    static func verify(_ trust: Trust, envelope data: Data, channel expected: String, tag expectedTag: String? = nil, now: Date = Date()) throws -> Release {
        _ = try checkChannel(expected)
        let envelope = try object(data, limit: 131072)
        try fields(envelope, ["schemaVersion", "keyId", "payload", "signature"])
        let keyID = try text(envelope, "keyId", max: 64)
        guard let key = trust.keys.first(where: { $0.keyID == keyID }) else { throw Failure("Update signature identity differs.") }
        try need(try integer(envelope, "schemaVersion") == 1, "Update signature identity differs.")
        guard let payload = Data(base64Encoded: try text(envelope, "payload", max: 100000)),
              let signature = Data(base64Encoded: try text(envelope, "signature", max: 2048)) else { throw Failure("Update signature encoding differs.") }
        try need(payload.count > 0 && payload.count <= 65536 && signature.count >= 256 && signature.count <= 1024, "Update signature size differs.")
        try need(try RSAKey.verify(payload: payload, signature: signature, spki: key.spki), "Update signature verification failed.")

        let p = try object(payload, limit: 65536)
        try fields(p, payloadFields)
        try need(try integer(p, "schemaVersion") == 1 && (try text(p, "product", max: 32)) == "Saker" && (try text(p, "platform", max: 16)) == platform
                 && (try text(p, "repository", max: 80)) == repository && (try text(p, "channel", max: 16)) == expected
                 && (try text(p, "architecture", max: 16)) == architecture, "Update product, platform, repository, channel or architecture differs.")
        let version = try Version(parsing: try text(p, "version", max: 32))
        try need(version >= minimumVersion, "GitHub releases require version 0.1.0 or later.")
        let tag = try text(p, "tag", max: 64)
        try need(tag == Self.tag(for: version, channel: expected) && (expectedTag == nil || tag == expectedTag), "Signed release tag differs.")
        let published = try utc(try text(p, "publishedUtc", max: 40)), expires = try utc(try text(p, "expiresUtc", max: 40))
        try need(published <= now.addingTimeInterval(300) && expires > now && expires > published && expires <= published.addingTimeInterval(120 * 86400),
                 "Update information expired or has invalid dates.")
        let schema = try integer(p, "profileSchema")
        try need(schema > 0 && schema <= 10000, "Invalid target profile schema.")
        let minimumSystem = try text(p, "minimumSystemVersion", max: 16)
        try need(minimumSystem.split(separator: ".").allSatisfy { Int($0) != nil } && !minimumSystem.isEmpty, "Invalid minimum macOS version.")
        guard let image = p["diskImage"] as? [String: Any] else { throw Failure("Signed artifact mapping or size differs.") }
        try fields(image, ["assetName", "sha256", "bytes"])
        let size = try integer(image, "bytes")
        try need((try text(image, "assetName", max: 80)) == diskImageAsset && size > 0 && size <= 1 << 30, "Signed artifact mapping or size differs.")
        return Release(version: version, notes: try text(p, "releaseNotes", max: 8000), published: published, expires: expires,
                       minimumSystemVersion: minimumSystem,
                       diskImage: Artifact(assetName: diskImageAsset, sha256: try digest(try text(image, "sha256", max: 64)), bytes: size),
                       envelope: data, channel: expected, tag: tag, profileSchema: schema,
                       engineCompatibility: try compatibility(try text(p, "engineCompatibility", max: 128)), keyID: key.keyID)
    }

    /// UTC only ("2026-12-03T01:02:03Z").
    static func utc(_ text: String) throws -> Date {
        try need(text.hasSuffix("Z"), "Update dates must be UTC.")
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = formatter.date(from: text) { return date }
        formatter.formatOptions = [.withInternetDateTime]
        guard let date = formatter.date(from: text) else { throw Failure("Update date differs.") }
        return date
    }

    /// Ordinary and automatic updates must be newer; only an explicit Development→Release return may pick an equal or
    /// older version. Returns whether this is such a return.
    @discardableResult
    static func isExplicitRevert(_ trust: Trust, target: Release, current: Version, requested: Bool) throws -> Bool {
        if !requested {
            try need(target.version > current, "Automatic and ordinary updates must be newer.")
            return false
        }
        try need(trust.installedChannel == "development" && target.channel == "release" && target.version <= current,
                 "Only an explicit Development to Release return may select an equal or older version.")
        return true
    }

    /// The installer's own check (`SakerUpdater --install`), whose arguments any process could give: the staged app must
    /// be the version of a manifest this Saker trusts, still valid, and newer than the installed one, unless it is a
    /// Development→Release return (an installed Development build, a Release manifest).
    @discardableResult
    static func checkInstall(_ trust: Trust, envelope: Data, staged: Version, current: Version, now: Date = Date()) throws -> Release {
        let release: Release
        if let signed = try? verify(trust, envelope: envelope, channel: "release", now: now) {
            release = signed
        } else {
            release = try verify(trust, envelope: envelope, channel: "development", now: now)
        }
        try need(release.version == staged, "The staged app is not the signed version.")
        try isExplicitRevert(trust, target: release, current: current, requested: release.version <= current)
        return release
    }

    // MARK: Addresses

    static func assetURL(tag: String, asset: String) throws -> URL {
        let prefixOK = tag.hasPrefix("macos-v") || tag.hasPrefix("macos-dev-v")
        let version = tag.replacingOccurrences(of: "macos-dev-v", with: "").replacingOccurrences(of: "macos-v", with: "")
        try need(prefixOK && (try? Version(parsing: version)) != nil && (asset == manifestAsset || asset == diskImageAsset), "Known release asset required.")
        return URL(string: "https://github.com/\(repository)/releases/download/\(tag)/\(asset)")!
    }

    /// The only places update traffic may go, including redirects.
    static func allowed(_ url: URL, api: Bool) -> Bool {
        guard url.scheme == "https", url.port == nil || url.port == 443, url.user == nil, url.password == nil, url.fragment == nil,
              url.absoluteString.count <= 16384, let host = url.host() else { return false }
        if api { return host == "api.github.com" && url.path() == "/repos/\(repository)/releases" }
        if host == "release-assets.githubusercontent.com" || host == "objects.githubusercontent.com" { return true }
        return host == "github.com" && url.query() == nil && url.path().hasPrefix("/\(repository)/releases/download/")
    }
}

// MARK: - RSA

/// RSA-PSS (SHA-256) with keys given as SubjectPublicKeyInfo DER, as .NET exports them. Only canonical RSA keys of at
/// least 3072 bits with the exponent 65537 are accepted, so a key ID (the SPKI's SHA-256) names exactly one key.
enum RSAKey {
    static func publicKey(spki: Data) throws -> SecKey {
        let (modulus, exponent) = try parse(spki: spki)
        try UpdateProtocol.need(exponent == Data([1, 0, 1]) && modulus.count * 8 >= 3072, "Unsupported update key.")
        try UpdateProtocol.need(encodeSPKI(modulus: modulus, exponent: exponent) == spki, "Unsupported update key.")
        let pkcs1 = DER.sequence(DER.integer(modulus) + DER.integer(exponent))
        let attributes: [CFString: Any] = [kSecAttrKeyType: kSecAttrKeyTypeRSA, kSecAttrKeyClass: kSecAttrKeyClassPublic]
        guard let key = SecKeyCreateWithData(pkcs1 as CFData, attributes as CFDictionary, nil) else { throw UpdateProtocol.Failure("Unsupported update key.") }
        return key
    }

    static func verify(payload: Data, signature: Data, spki: Data) throws -> Bool {
        let key = try publicKey(spki: spki)
        return SecKeyVerifySignature(key, .rsaSignatureMessagePSSSHA256, payload as CFData, signature as CFData, nil)
    }

    /// SubjectPublicKeyInfo for an RSA key, the way .NET and OpenSSL write it.
    static func encodeSPKI(modulus: Data, exponent: Data) -> Data {
        let algorithm = DER.sequence(Data([0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01, 0x05, 0x00]))
        let key = DER.sequence(DER.integer(modulus) + DER.integer(exponent))
        return DER.sequence(algorithm + DER.tagged(0x03, Data([0]) + key))
    }

    /// Modulus and exponent (without leading zero bytes) from an RSA SubjectPublicKeyInfo.
    static func parse(spki: Data) throws -> (Data, Data) {
        var reader = DER.Reader(spki)
        var outer = try reader.read(0x30)
        try UpdateProtocol.need(reader.isAtEnd, "Unsupported update key.")
        _ = try outer.read(0x30)
        var bits = try outer.read(0x03)
        try UpdateProtocol.need(outer.isAtEnd && bits.remaining.first == 0, "Unsupported update key.")
        bits.skip(1)
        var key = try bits.read(0x30)
        let modulus = try key.read(0x02).remaining, exponent = try key.read(0x02).remaining
        try UpdateProtocol.need(key.isAtEnd && bits.isAtEnd, "Unsupported update key.")
        return (modulus.drop { $0 == 0 }, exponent.drop { $0 == 0 })
    }
}

enum DER {
    static func length(_ count: Int) -> Data {
        if count < 0x80 { return Data([UInt8(count)]) }
        var bytes: [UInt8] = []
        var value = count
        while value > 0 { bytes.insert(UInt8(value & 0xFF), at: 0); value >>= 8 }
        return Data([0x80 | UInt8(bytes.count)] + bytes)
    }

    static func tagged(_ tag: UInt8, _ content: Data) -> Data { Data([tag]) + length(content.count) + content }
    static func sequence(_ content: Data) -> Data { tagged(0x30, content) }
    /// A positive INTEGER from big-endian magnitude bytes.
    static func integer(_ magnitude: Data) -> Data {
        var bytes = Data(magnitude.drop { $0 == 0 })
        if bytes.isEmpty || bytes.first! & 0x80 != 0 { bytes.insert(0, at: 0) }
        return tagged(0x02, bytes)
    }

    struct Reader {
        private(set) var remaining: Data
        init(_ data: Data) { remaining = Data(data) }
        var isAtEnd: Bool { remaining.isEmpty }
        mutating func skip(_ count: Int) { remaining = remaining.dropFirst(count) }

        /// Reads one element with `tag` (definite, minimal lengths only) and returns a reader over its content.
        mutating func read(_ tag: UInt8) throws -> Reader {
            let bytes = [UInt8](remaining)
            try UpdateProtocol.need(bytes.count >= 2 && bytes[0] == tag, "Unsupported update key.")
            var length = Int(bytes[1]), offset = 2
            if length & 0x80 != 0 {
                let count = length & 0x7F
                try UpdateProtocol.need(count >= 1 && count <= 3 && bytes.count >= 2 + count && bytes[2] != 0, "Unsupported update key.")
                length = bytes[2..<(2 + count)].reduce(0) { $0 << 8 | Int($1) }
                try UpdateProtocol.need(length >= 0x80, "Unsupported update key.")
                offset += count
            }
            try UpdateProtocol.need(bytes.count >= offset + length, "Unsupported update key.")
            let content = Data(bytes[offset..<(offset + length)])
            remaining = Data(bytes[(offset + length)...])
            return Reader(content)
        }
    }
}

// MARK: - JSON shape

/// Rejects JSON with repeated object keys or more than 16 levels of nesting, which `JSONSerialization` would accept.
enum JSONShape {
    static func check(_ data: Data) throws {
        let bytes = [UInt8](data)
        var index = 0
        func skipSpace() { while index < bytes.count, [0x20, 0x09, 0x0A, 0x0D].contains(bytes[index]) { index += 1 } }
        func string() throws -> String {
            try UpdateProtocol.need(index < bytes.count && bytes[index] == 0x22, "Update metadata is not valid JSON.")
            let start = index
            index += 1
            while index < bytes.count, bytes[index] != 0x22 {
                index += bytes[index] == 0x5C ? 2 : 1
            }
            try UpdateProtocol.need(index < bytes.count, "Update metadata is not valid JSON.")
            index += 1
            guard let decoded = try? JSONSerialization.jsonObject(with: Data(bytes[start..<index]), options: .fragmentsAllowed) as? String else {
                throw UpdateProtocol.Failure("Update metadata is not valid JSON.")
            }
            return decoded
        }
        func value(_ depth: Int) throws {
            try UpdateProtocol.need(depth <= 16, "Update metadata is nested too deeply.")
            skipSpace()
            try UpdateProtocol.need(index < bytes.count, "Update metadata is not valid JSON.")
            switch bytes[index] {
            case 0x7B:  // {
                index += 1
                var names = Set<String>()
                skipSpace()
                if index < bytes.count, bytes[index] == 0x7D { index += 1; return }
                while true {
                    skipSpace()
                    let name = try string()
                    try UpdateProtocol.need(names.insert(name.lowercased()).inserted, "Duplicate update field.")
                    skipSpace()
                    try UpdateProtocol.need(index < bytes.count && bytes[index] == 0x3A, "Update metadata is not valid JSON.")
                    index += 1
                    try value(depth + 1)
                    skipSpace()
                    try UpdateProtocol.need(index < bytes.count, "Update metadata is not valid JSON.")
                    if bytes[index] == 0x2C { index += 1; continue }
                    try UpdateProtocol.need(bytes[index] == 0x7D, "Update metadata is not valid JSON.")
                    index += 1
                    return
                }
            case 0x5B:  // [
                index += 1
                skipSpace()
                if index < bytes.count, bytes[index] == 0x5D { index += 1; return }
                while true {
                    try value(depth + 1)
                    skipSpace()
                    try UpdateProtocol.need(index < bytes.count, "Update metadata is not valid JSON.")
                    if bytes[index] == 0x2C { index += 1; continue }
                    try UpdateProtocol.need(bytes[index] == 0x5D, "Update metadata is not valid JSON.")
                    index += 1
                    return
                }
            case 0x22:
                _ = try string()
            default:
                while index < bytes.count, ![0x2C, 0x7D, 0x5D, 0x20, 0x09, 0x0A, 0x0D].contains(bytes[index]) { index += 1 }
            }
        }
        try value(0)
        skipSpace()
        try UpdateProtocol.need(index == bytes.count, "Update metadata is not valid JSON.")
    }
}
