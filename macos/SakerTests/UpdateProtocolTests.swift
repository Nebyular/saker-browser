import CryptoKit
import Foundation
import Security
import Testing
@testable import Saker

struct UpdateProtocolTests {
    struct Signer {
        let key: SecKey
        let spki: Data
        var keyID: String { UpdateProtocol.hex(SHA256.hash(data: spki)) }

        init(bits: Int = 3072) throws {
            let attributes: [CFString: Any] = [kSecAttrKeyType: kSecAttrKeyTypeRSA, kSecAttrKeySizeInBits: bits]
            key = SecKeyCreateRandomKey(attributes as CFDictionary, nil)!
            let pkcs1 = SecKeyCopyExternalRepresentation(SecKeyCopyPublicKey(key)!, nil)! as Data
            var reader = DER.Reader(pkcs1)
            var sequence = try reader.read(0x30)
            let modulus = try sequence.read(0x02).remaining.drop { $0 == 0 }, exponent = try sequence.read(0x02).remaining.drop { $0 == 0 }
            spki = RSAKey.encodeSPKI(modulus: Data(modulus), exponent: Data(exponent))
        }

        func trust(channel: String = "development", role: String = "primary") -> Data {
            let value: [String: Any] = ["schemaVersion": 3, "repository": UpdateProtocol.repository,
                                        "keys": [["keyId": keyID, "signingSpkiBase64": spki.base64EncodedString(), "role": role]],
                                        "installedChannel": channel, "profileSchema": 1, "engineCompatibility": "system-webkit-macos27-profile1"]
            return try! JSONSerialization.data(withJSONObject: value)
        }

        func envelope(payload: Data, keyID: String? = nil) -> Data {
            let signature = SecKeyCreateSignature(key, .rsaSignatureMessagePSSSHA256, payload as CFData, nil)! as Data
            let value: [String: Any] = ["schemaVersion": 1, "keyId": keyID ?? self.keyID, "payload": payload.base64EncodedString(),
                                        "signature": signature.base64EncodedString()]
            return try! JSONSerialization.data(withJSONObject: value)
        }
    }

    static let now = Date(timeIntervalSince1970: 1_796_000_000)

    static func payload(version: String = "0.1.1", channel: String = "development", tag: String? = nil, published: Date = now.addingTimeInterval(-3600),
                        days: Double = 90, changes: [String: Any] = [:]) -> [String: Any] {
        let formatter = ISO8601DateFormatter()
        var value: [String: Any] = [
            "schemaVersion": 1, "product": "Saker", "platform": "macos", "repository": UpdateProtocol.repository, "channel": channel,
            "tag": tag ?? (channel == "release" ? "macos-v" : "macos-dev-v") + version, "version": version, "architecture": "arm64",
            "minimumSystemVersion": "27.0", "publishedUtc": formatter.string(from: published),
            "expiresUtc": formatter.string(from: published.addingTimeInterval(days * 86400)), "releaseNotes": "Notes.", "profileSchema": 1,
            "engineCompatibility": "system-webkit-macos27-profile1",
            "diskImage": ["assetName": UpdateProtocol.diskImageAsset, "sha256": String(repeating: "ab", count: 32), "bytes": 1000],
        ]
        value.merge(changes) { $1 }
        return value
    }

    static func data(_ value: [String: Any]) -> Data { try! JSONSerialization.data(withJSONObject: value) }

    @Test func acceptsAProperlySignedManifest() throws {
        let signer = try Signer()
        let trust = try UpdateProtocol.readTrust(signer.trust())
        let release = try UpdateProtocol.verify(trust, envelope: signer.envelope(payload: Self.data(Self.payload())), channel: "development",
                                                tag: "macos-dev-v0.1.1", now: Self.now)
        #expect(release.version == UpdateProtocol.Version(0, 1, 1))
        #expect(release.diskImage.bytes == 1000)
        #expect(release.keyID == signer.keyID)
    }

    @Test func refusesTamperingAndMismatches() throws {
        let signer = try Signer(), other = try Signer()
        let trust = try UpdateProtocol.readTrust(signer.trust())
        func refuses(_ envelope: Data, channel: String = "development", tag: String? = nil) {
            #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.verify(trust, envelope: envelope, channel: channel, tag: tag, now: Self.now) }
        }
        // Signed by a key the trust does not hold, or under the right key ID with the wrong key.
        refuses(other.envelope(payload: Self.data(Self.payload())))
        refuses(other.envelope(payload: Self.data(Self.payload()), keyID: signer.keyID))
        // A changed payload under the old signature.
        var envelope = try JSONSerialization.jsonObject(with: signer.envelope(payload: Self.data(Self.payload()))) as! [String: Any]
        envelope["payload"] = Self.data(Self.payload(version: "9.9.9")).base64EncodedString()
        refuses(Self.data(envelope))
        // Wrong channel, tag, product, platform, architecture or repository inside the signed payload.
        refuses(signer.envelope(payload: Self.data(Self.payload())), channel: "release")
        refuses(signer.envelope(payload: Self.data(Self.payload())), tag: "macos-dev-v0.1.2")
        refuses(signer.envelope(payload: Self.data(Self.payload(tag: "macos-v0.1.1"))))
        for (field, value) in [("product", "Other"), ("platform", "windows"), ("architecture", "x64"), ("repository", "someone/else")] {
            refuses(signer.envelope(payload: Self.data(Self.payload(changes: [field: value]))))
        }
        // Expired, published in the future, valid for more than 120 days, older than 0.1.0, extra fields.
        refuses(signer.envelope(payload: Self.data(Self.payload(published: Self.now.addingTimeInterval(-100 * 86400), days: 90))))
        refuses(signer.envelope(payload: Self.data(Self.payload(published: Self.now.addingTimeInterval(3600)))))
        refuses(signer.envelope(payload: Self.data(Self.payload(days: 121))))
        refuses(signer.envelope(payload: Self.data(Self.payload(version: "0.0.9"))))
        refuses(signer.envelope(payload: Self.data(Self.payload(changes: ["extra": true]))))
        refuses(signer.envelope(payload: Self.data(Self.payload(version: "1.02.3"))))
        // A repeated field, which JSONSerialization alone would accept.
        let text = String(decoding: Self.data(Self.payload()), as: UTF8.self)
        let repeated = Data(text.replacingOccurrences(of: "{\"", with: "{\"releaseNotes\":\"Other.\",\"", options: .anchored).utf8)
        refuses(signer.envelope(payload: repeated))
    }

    @Test func onlyAnExplicitDevelopmentToReleaseReturnMayGoBack() throws {
        let signer = try Signer()
        let developmentTrust = try UpdateProtocol.readTrust(signer.trust(channel: "development"))
        let releaseTrust = try UpdateProtocol.readTrust(signer.trust(channel: "release"))
        let release = try UpdateProtocol.verify(developmentTrust, envelope: signer.envelope(payload: Self.data(Self.payload(version: "0.1.0", channel: "release"))),
                                                channel: "release", now: Self.now)
        let current = UpdateProtocol.Version(0, 2, 0)
        #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.isExplicitRevert(developmentTrust, target: release, current: current, requested: false) }
        #expect(try UpdateProtocol.isExplicitRevert(developmentTrust, target: release, current: current, requested: true))
        #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.isExplicitRevert(releaseTrust, target: release, current: current, requested: true) }
        #expect(try !UpdateProtocol.isExplicitRevert(releaseTrust, target: release, current: UpdateProtocol.Version(0, 0, 9), requested: false))
    }

    @Test func theInstallerInstallsOnlyNewerSignedVersionsOrAReturn() throws {
        let signer = try Signer(), other = try Signer()
        let developmentTrust = try UpdateProtocol.readTrust(signer.trust(channel: "development"))
        let releaseTrust = try UpdateProtocol.readTrust(signer.trust(channel: "release"))
        func envelope(_ version: String, _ channel: String, by key: Signer? = nil) -> Data {
            (key ?? signer).envelope(payload: Self.data(Self.payload(version: version, channel: channel)))
        }
        let v = { (text: String) in try UpdateProtocol.Version(parsing: text) }
        func installs(_ trust: UpdateProtocol.Trust, _ envelope: Data, staged: String, current: String) -> Bool {
            (try? UpdateProtocol.checkInstall(trust, envelope: envelope, staged: v(staged), current: v(current), now: Self.now)) != nil
        }
        // Newer, on either channel.
        #expect(installs(releaseTrust, envelope("0.2.0", "release"), staged: "0.2.0", current: "0.1.1"))
        #expect(installs(developmentTrust, envelope("0.2.0", "development"), staged: "0.2.0", current: "0.1.1"))
        // Older or equal: refused, except a Release manifest over an installed Development build.
        #expect(!installs(releaseTrust, envelope("0.1.0", "release"), staged: "0.1.0", current: "0.1.1"))
        #expect(!installs(releaseTrust, envelope("0.1.1", "release"), staged: "0.1.1", current: "0.1.1"))
        #expect(!installs(developmentTrust, envelope("0.1.0", "development"), staged: "0.1.0", current: "0.1.1"))
        #expect(installs(developmentTrust, envelope("0.1.0", "release"), staged: "0.1.0", current: "0.1.1"))
        // The staged app must be the signed version, under a trusted key, before the manifest expires.
        #expect(!installs(releaseTrust, envelope("0.2.0", "release"), staged: "0.1.0", current: "0.1.1"))
        #expect(!installs(releaseTrust, envelope("0.2.0", "release", by: other), staged: "0.2.0", current: "0.1.1"))
        let expired = signer.envelope(payload: Self.data(Self.payload(version: "0.2.0", channel: "release", published: Self.now.addingTimeInterval(-100 * 86400))))
        #expect(!installs(releaseTrust, expired, staged: "0.2.0", current: "0.1.1"))
        #expect(!installs(releaseTrust, Data("{}".utf8), staged: "0.2.0", current: "0.1.1"))
    }

    @Test func trustAcceptsOnlyStrongCanonicalKeys() throws {
        let weak = try Signer(bits: 2048)
        #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.readTrust(weak.trust()) }
        let signer = try Signer()
        var trust = try JSONSerialization.jsonObject(with: signer.trust()) as! [String: Any]
        var key = (trust["keys"] as! [[String: Any]])[0]
        key["keyId"] = String(repeating: "0", count: 64)
        trust["keys"] = [key]
        #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.readTrust(Self.data(trust)) }
        #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.readTrust(signer.trust(role: "backup")) }
    }

    @Test func theShippedTrustFileHoldsTheWindowsKeys() throws {
        // The copy built into the app (the test host), so the tests never read the source folder in ~/Documents,
        // which would make macOS ask for access to Documents.
        let url = try #require(Bundle.main.url(forResource: "SakerUpdates", withExtension: "json"))
        let trust = try UpdateProtocol.readTrust(Data(contentsOf: url))
        #expect(trust.keys.map(\.keyID) == ["4f52f0d2218dca83e714ad066865f87bb02172313bab68d44473dadced8212a3",
                                             "fadb7253b867b0cbd388dd570d1b3fb274e4836de759bc05a9835c9d47d6ca10"])
    }

    @Test func updateTrafficStaysOnGitHub() throws {
        #expect(UpdateProtocol.allowed(URL(string: "https://api.github.com/repos/Nebyular/saker-browser/releases?per_page=100&page=1")!, api: true))
        #expect(UpdateProtocol.allowed(URL(string: "https://github.com/Nebyular/saker-browser/releases/download/macos-v0.1.1/Saker-macos-arm64.dmg")!, api: false))
        #expect(UpdateProtocol.allowed(URL(string: "https://release-assets.githubusercontent.com/x?sig=1")!, api: false))
        for bad in ["http://github.com/Nebyular/saker-browser/releases/download/a", "https://github.com/other/repo/releases/download/a",
                    "https://evil.example/Nebyular/saker-browser/releases/download/a", "https://github.com:8443/Nebyular/saker-browser/releases/download/a",
                    "https://user@github.com/Nebyular/saker-browser/releases/download/a"] {
            #expect(!UpdateProtocol.allowed(URL(string: bad)!, api: false), "\(bad)")
        }
        #expect(!UpdateProtocol.allowed(URL(string: "https://api.github.com/repos/other/repo/releases")!, api: true))
        #expect(try UpdateProtocol.assetURL(tag: "macos-dev-v0.1.1", asset: UpdateProtocol.manifestAsset).absoluteString
                == "https://github.com/Nebyular/saker-browser/releases/download/macos-dev-v0.1.1/Saker-update-macos-arm64.json")
        #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.assetURL(tag: "v0.1.1", asset: UpdateProtocol.manifestAsset) }
        #expect(throws: UpdateProtocol.Failure.self) { try UpdateProtocol.assetURL(tag: "macos-v0.1.1", asset: "other.dmg") }
    }
}
