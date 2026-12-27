// Signs a macOS update manifest for a notarised disk image, as windows/packaging/release-signer does for Windows.
//
// Build:  swiftc -O -parse-as-library Shared/UpdateProtocol.swift tools/release/sign-update.swift -o sign-update
// Run:    op read "op://<vault>/<item>/<field>" | ./sign-update --dmg Saker-macos-arm64.dmg --version 0.1.1 \
//           --channel development --notes notes.txt --trust Saker/Resources/SakerUpdates.json --out Saker-update-macos-arm64.json
//
// The key is one unencrypted PKCS#8 PEM (BEGIN PRIVATE KEY), RSA-3072, read from standard input straight out of 1Password
// (other programs can read a file or an environment variable), and never written, printed or logged. Its public key must be one of the trust file's keys, so a manifest is never signed by a key
// Saker would not accept.
import CryptoKit
import Foundation
import Security

@main
enum SignUpdate {
    static func main() {
        do { try run() } catch {
            FileHandle.standardError.write(Data("sign-update: \(error.localizedDescription)\n".utf8))
            exit(1)
        }
    }

    static func argument(_ name: String) throws -> String {
        let args = CommandLine.arguments
        guard let index = args.firstIndex(of: name), index + 1 < args.count else { throw UpdateProtocol.Failure("\(name) is required.") }
        return args[index + 1]
    }

    static func run() throws {
        let channel = try UpdateProtocol.checkChannel(try argument("--channel"))
        let version = try UpdateProtocol.Version(parsing: try argument("--version"))
        let dmg = URL(fileURLWithPath: try argument("--dmg"))
        let notes = try String(contentsOf: URL(fileURLWithPath: try argument("--notes")), encoding: .utf8)
        let trust = try UpdateProtocol.readTrust(Data(contentsOf: URL(fileURLWithPath: try argument("--trust"))))
        let output = URL(fileURLWithPath: try argument("--out"))
        let validDays = Int((try? argument("--valid-days")) ?? "90") ?? 90
        try UpdateProtocol.need(validDays > 0 && validDays <= 120, "--valid-days must be 1 to 120.")

        let data = try Data(contentsOf: dmg)
        let published = Date()
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime]
        let payload: [String: Any] = [
            "schemaVersion": 1, "product": "Saker", "platform": UpdateProtocol.platform, "repository": UpdateProtocol.repository,
            "channel": channel, "tag": UpdateProtocol.tag(for: version, channel: channel), "version": version.description,
            "architecture": UpdateProtocol.architecture, "minimumSystemVersion": "27.0",
            "publishedUtc": formatter.string(from: published),
            "expiresUtc": formatter.string(from: published.addingTimeInterval(Double(validDays) * 86400)),
            "releaseNotes": notes, "profileSchema": trust.profileSchema, "engineCompatibility": trust.engineCompatibility,
            "diskImage": ["assetName": UpdateProtocol.diskImageAsset, "sha256": UpdateProtocol.hex(SHA256.hash(data: data)), "bytes": data.count],
        ]
        let payloadData = try JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys])

        guard isatty(0) == 0, let input = try FileHandle.standardInput.read(upToCount: 1 << 16),
              let pem = String(data: input, encoding: .utf8), !pem.isEmpty else {
            throw UpdateProtocol.Failure("Pipe the signing key in on standard input.")
        }
        let (privateKey, spki) = try loadKey(pem: pem)
        let keyID = UpdateProtocol.hex(SHA256.hash(data: spki))
        try UpdateProtocol.need(trust.keys.contains { $0.keyID == keyID }, "The signing key is not one of the trust file's keys.")
        var error: Unmanaged<CFError>?
        guard let signature = SecKeyCreateSignature(privateKey, .rsaSignatureMessagePSSSHA256, payloadData as CFData, &error) as Data? else {
            throw UpdateProtocol.Failure("Signing failed.")
        }
        let envelope: [String: Any] = ["schemaVersion": 1, "keyId": keyID, "payload": payloadData.base64EncodedString(),
                                       "signature": signature.base64EncodedString()]
        let envelopeData = try JSONSerialization.data(withJSONObject: envelope, options: [.sortedKeys])
        // Never publish what Saker would refuse.
        _ = try UpdateProtocol.verify(trust, envelope: envelopeData, channel: channel, tag: UpdateProtocol.tag(for: version, channel: channel))
        try envelopeData.write(to: output, options: .withoutOverwriting)
        print("Signed \(UpdateProtocol.tag(for: version, channel: channel)) with key \(keyID.prefix(12))…: \(output.path)")
    }

    /// An RSA-3072 private key from a PKCS#8 PEM, with its SubjectPublicKeyInfo.
    static func loadKey(pem: String) throws -> (SecKey, Data) {
        let lines = pem.split(whereSeparator: \.isNewline).map(String.init)
        try UpdateProtocol.need(lines.first == "-----BEGIN PRIVATE KEY-----" && lines.last == "-----END PRIVATE KEY-----",
                                "Standard input must hold one unencrypted PKCS#8 PEM (BEGIN PRIVATE KEY).")
        guard let der = Data(base64Encoded: lines.dropFirst().dropLast().joined()) else { throw UpdateProtocol.Failure("The signing key is damaged.") }
        var reader = DER.Reader(der)
        var info = try reader.read(0x30)
        _ = try info.read(0x02)
        _ = try info.read(0x30)
        let pkcs1 = try info.read(0x04).remaining
        let attributes: [CFString: Any] = [kSecAttrKeyType: kSecAttrKeyTypeRSA, kSecAttrKeyClass: kSecAttrKeyClassPrivate]
        guard let key = SecKeyCreateWithData(pkcs1 as CFData, attributes as CFDictionary, nil),
              let publicKey = SecKeyCopyPublicKey(key),
              let publicPKCS1 = SecKeyCopyExternalRepresentation(publicKey, nil) as Data? else { throw UpdateProtocol.Failure("The signing key is damaged.") }
        var pub = DER.Reader(publicPKCS1)
        var sequence = try pub.read(0x30)
        let modulus = try sequence.read(0x02).remaining.drop { $0 == 0 }, exponent = try sequence.read(0x02).remaining.drop { $0 == 0 }
        try UpdateProtocol.need(modulus.count * 8 == 3072, "RSA-3072 signing key required.")
        return (key, RSAKey.encodeSPKI(modulus: Data(modulus), exponent: Data(exponent)))
    }
}
