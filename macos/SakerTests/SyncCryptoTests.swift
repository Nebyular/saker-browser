import CryptoKit
import Foundation
import Security
import Testing
@testable import Saker

/// Reading a vector: a missing or mistyped field fails the test instead of trapping the test host.
extension JSONValue {
    func text(_ key: String) throws -> String { try #require(self[key]?.string, "vector field \(key)") }
    func number(_ key: String) throws -> Int64 { try #require(self[key]?.int, "vector field \(key)") }
    func list(_ key: String) throws -> [JSONValue] { try #require(self[key]?.array, "vector field \(key)") }
    func value(_ key: String) throws -> JSONValue { try #require(self[key], "vector field \(key)") }
}

/// The spec's test vectors (saker-sync-server: docs/sync/test-vectors.json, made with `go run ./cmd/vectors`),
/// copied here because tests never read the source folder. Regenerate the copy when the vectors change.
struct SyncCryptoTests {
    static func vectors() throws -> JSONValue { try JSONValue.decode(Data(vectorsJSON.utf8)) }

    /// Lower-case or upper-case hex; anything else fails the test.
    private func hex(_ text: String) throws -> Data {
        let digits = Array(text.utf8)
        try #require(digits.count % 2 == 0, "odd-length hex")
        var data = Data()
        for pair in stride(from: 0, to: digits.count, by: 2) {
            let byte = try #require(UInt8(String(decoding: digits[pair..<pair + 2], as: UTF8.self), radix: 16), "bad hex")
            data.append(byte)
        }
        return data
    }

    private func b64(_ text: String) throws -> Data { try #require(Data(base64Encoded: text), "bad base64") }

    @Test(arguments: 0..<3) func kdfVectors(_ index: Int) throws {
        let all = try Self.vectors().list("kdf")
        try #require(all.indices.contains(index))
        let vector = all[index]
        let passphrase = try vector.text("passphrase")
        #expect(Data(passphrase.precomposedStringWithCanonicalMapping.utf8) == (try hex(vector.text("passphraseNfcUtf8Hex"))))
        let salt = try b64(vector.text("saltBase64"))
        let memory = Int(try vector.number("memoryKiB")), iterations = Int(try vector.number("iterations"))
        let stretched = try SyncCrypto.stretch(passphrase: passphrase, salt: salt, memoryKiB: memory, iterations: iterations)
        #expect(stretched == (try hex(vector.text("stretchedHex"))))
        let keys = try SyncCrypto.deriveKeys(passphrase: passphrase, salt: salt, memoryKiB: memory, iterations: iterations)
        #expect(keys.masterKey == (try hex(vector.text("masterKeyHex"))))
        #expect(keys.authKey == (try hex(vector.text("authKeyHex"))))
        #expect(keys.authKey.base64EncodedString() == (try vector.text("authKeyBase64")))
    }

    @Test func nfcTypedWithACombiningAccentGivesTheSameKeys() throws {
        let all = try Self.vectors().list("kdf")
        try #require(all.count > 1)
        let vector = all[1]
        let typed = try vector.text("passphrase")
        let decomposed = typed.decomposedStringWithCanonicalMapping
        #expect(Array(decomposed.unicodeScalars) != Array(typed.precomposedStringWithCanonicalMapping.unicodeScalars))
        let keys = try SyncCrypto.deriveKeys(passphrase: decomposed, salt: try b64(vector.text("saltBase64")), memoryKiB: 65536, iterations: 3)
        #expect(keys.authKey == (try hex(vector.text("authKeyHex"))))
    }

    @Test func refusesParametersOutsideTheSpecsRange() {
        let salt = Data(count: 16)
        #expect(SyncCrypto.acceptable(memoryKiB: 65536, iterations: 3, salt: salt))
        #expect(SyncCrypto.acceptable(memoryKiB: 1_048_576, iterations: 10, salt: salt))
        // Nothing weaker than the defaults (spec 3.1): what a hostile server would ask for to make guessing cheaper.
        #expect(!SyncCrypto.acceptable(memoryKiB: 19456, iterations: 2, salt: salt))
        #expect(!SyncCrypto.acceptable(memoryKiB: 65535, iterations: 3, salt: salt))
        #expect(!SyncCrypto.acceptable(memoryKiB: 65536, iterations: 2, salt: salt))
        #expect(!SyncCrypto.acceptable(memoryKiB: 1_048_577, iterations: 3, salt: salt))
        #expect(!SyncCrypto.acceptable(memoryKiB: 65536, iterations: 11, salt: salt))
        // A salt of exactly 16 bytes: never a short one a server could give every account.
        #expect(!SyncCrypto.acceptable(memoryKiB: 65536, iterations: 3, salt: Data(count: 8)))
        #expect(!SyncCrypto.acceptable(memoryKiB: 65536, iterations: 3, salt: Data(count: 15)))
        #expect(!SyncCrypto.acceptable(memoryKiB: 65536, iterations: 3, salt: Data(count: 17)))
        #expect(!SyncCrypto.acceptable(memoryKiB: 65536, iterations: 3, salt: Data()))
        #expect(throws: SyncCrypto.CryptoError.unsupportedParameters) {
            try SyncCrypto.deriveKeys(passphrase: "twelve chars", salt: Data(count: 16), memoryKiB: 8, iterations: 1)
        }
        #expect(throws: SyncCrypto.CryptoError.unsupportedParameters) {
            try SyncCrypto.deriveKeys(passphrase: "twelve chars", salt: Data(count: 8), memoryKiB: 65536, iterations: 3)
        }
        #expect(throws: SyncCrypto.CryptoError.unsupportedParameters) {
            try SyncCrypto.stretch(passphrase: "twelve chars", salt: Data(count: 16), memoryKiB: 19456, iterations: 2)
        }
    }

    @Test func bundleVector() throws {
        let bundle = try Self.vectors().value("bundle")
        let key = try hex(bundle.text("masterKeyHex"))
        let nonce = try b64(bundle.text("nonceBase64"))
        let plaintext = Data(try bundle.text("plaintext").utf8)
        #expect(try bundle.text("aad") == "saker-sync v1 bundle")
        let sealed = try SyncCrypto.seal(plaintext, key: key, aad: SyncCrypto.bundleAAD, nonce: nonce)
        #expect(sealed.ciphertext == (try b64(bundle.text("ciphertextBase64"))))
        #expect(try SyncCrypto.open(sealed, key: key, aad: SyncCrypto.bundleAAD) == plaintext)
        // A different AAD, key or one changed byte is a damaged bundle.
        #expect(throws: SyncCrypto.CryptoError.damaged) { try SyncCrypto.open(sealed, key: key, aad: Data("x".utf8)) }
        var tampered = sealed
        let first = try #require(tampered.ciphertext.indices.first)
        tampered.ciphertext[first] ^= 1
        #expect(throws: SyncCrypto.CryptoError.damaged) { try SyncCrypto.open(tampered, key: key, aad: SyncCrypto.bundleAAD) }
        // Short or empty input is refused, never read past its end.
        #expect(throws: SyncCrypto.CryptoError.damaged) { try SyncCrypto.open(.init(nonce: nonce, ciphertext: Data()), key: key, aad: SyncCrypto.bundleAAD) }
        #expect(throws: SyncCrypto.CryptoError.damaged) { try SyncCrypto.open(.init(nonce: Data(), ciphertext: sealed.ciphertext), key: key, aad: SyncCrypto.bundleAAD) }
        let keys = try SyncBundle(plaintext: plaintext)
        #expect(keys.spaces["8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b"]?.dataKey == (try b64("QEFCQ0RFRkdISUpLTE1OT1BRUlNUVVZXWFlaW1xdXl8=")))
        // The revision is inside the bundle, and must be the one it is stored as (spec 3.2).
        #expect(keys.revision == 1)
        let wrapped = SyncAPI.Bundle(nonce: nonce, ciphertext: sealed.ciphertext, revision: 1)
        #expect(try SyncBundle.open(wrapped, masterKey: key, version: 1) == keys)
        for revision in [Int64(2), 0] {
            #expect(throws: SyncError.bundleMismatch) {
                try SyncBundle.open(SyncAPI.Bundle(nonce: nonce, ciphertext: sealed.ciphertext, revision: revision), masterKey: key, version: 1)
            }
        }
        #expect(throws: SyncError.bundleMismatch) {
            try SyncBundle.open(SyncAPI.Bundle(nonce: nonce, ciphertext: sealed.ciphertext, revision: nil), masterKey: key, version: 1)
        }
        #expect(throws: SyncError.wrongPassphrase) { try SyncBundle.open(wrapped, masterKey: SyncCrypto.random(32), version: 1) }
    }

    /// A server can't give an old bundle a new number: the revision it is sealed with is inside.
    @Test func bundleRevisionIsSealedInside() throws {
        let masterKey = SyncCrypto.random(32)
        var bundle = SyncBundle()
        _ = bundle.addSpace()
        let old = try bundle.seal(masterKey: masterKey, revision: 3)
        #expect(old.revision == 3 && bundle.revision == 3)
        _ = bundle.addSpace()
        let new = try bundle.seal(masterKey: masterKey, revision: 4)
        #expect(try SyncBundle.open(new, masterKey: masterKey, version: 2).spaces.count == 2)
        var replayed = old
        replayed.revision = 4
        #expect(throws: SyncError.bundleMismatch) { try SyncBundle.open(replayed, masterKey: masterKey, version: 2) }
        // A bundle without a revision inside (as before this check) is refused, with its own explanation.
        let bare = try SyncCrypto.seal(Data(#"{"v":2,"spaces":{}}"#.utf8), key: masterKey, aad: SyncCrypto.bundleAAD2)
        #expect(SyncError.bundleOutdated.localizedDescription.contains("set up sync again"))
        #expect(throws: SyncError.bundleOutdated) {
            try SyncBundle.open(SyncAPI.Bundle(nonce: bare.nonce, ciphertext: bare.ciphertext, revision: 1), masterKey: masterKey, version: 2)
        }
    }

    /// Spec 3.5: a new rotation never reuses a pending `dataKeyNext`; the pending key stays only for opening records
    /// until they are sealed again.
    @Test func aNewRotationNeverReusesAPendingKey() throws {
        var bundle = SyncBundle()
        let space = bundle.addSpace()
        let original = try #require(bundle.spaces[space])
        bundle.startRotation(device: "a", linked: space, now: 1)
        let first = try #require(bundle.spaces[space]?.dataKeyNext)
        bundle.startRotation(device: "b", linked: space, now: 2)
        let keys = try #require(bundle.spaces[space])
        let second = try #require(keys.dataKeyNext)
        #expect(second != first && keys.dataKey == original.dataKey && keys.dataKeysOld == [first])
        #expect(keys.openingKeys == [second] && keys.everyKey == [second, original.dataKey, first] && keys.sealKey == second)
        #expect(keys.idKeyNext != nil && keys.idKeyNext != original.idKey && keys.currentIDKey == keys.idKeyNext)
        #expect(bundle.shouldFinishRotation(of: space, device: "b", lastSettled: 1, now: 3) && !bundle.shouldFinishRotation(of: space, device: "a", lastSettled: 1, now: 3))

        // Records this device knows, under the original key or the given-up one, are sealed again with the fresh key. Every
        // other id is emptied: one it never saw, one that doesn't open, one larger than the server takes.
        let aad = { (id: String) in SyncCrypto.recordAAD(space: space, collection: "favourites", id: id) }
        var known: [String: SyncKnownRecord] = [:]
        func envelope(_ id: String, _ key: Data, size: Int = 40, cursor: Int64, isKnown: Bool = true) throws -> SyncAPI.Envelope {
            let payload = JSONValue.object(["v": .int(2), "changed": .string("1765595700000-0000-a"), "title": .string(String(repeating: "x", count: size))])
            let sealed = try SyncCrypto.seal(payload.canonicalData, key: key, aad: aad(id))
            if isKnown { known["favourites/" + id] = .init(stamp: "1765595700000-0000-a", digest: SyncCrypto.shortDigest(payload.canonicalData)) }
            var envelope = SyncAPI.Envelope(space: space, collection: "favourites", id: id, nonce: sealed.nonce, ciphertext: sealed.ciphertext, deleted: false)
            envelope.cursor = cursor
            return envelope
        }
        let input = [try envelope("old", original.dataKey, cursor: 1), try envelope("pending", first, cursor: 2),
                     try envelope("done", second, cursor: 3), try envelope("damaged", SyncCrypto.random(32), cursor: 4),
                     try envelope("huge", first, size: 2000, cursor: 5), try envelope("unseen", original.dataKey, cursor: 6, isKnown: false)]
        let knowledge = SyncEngine.Knowledge(known: known, visits: [:], deletedVisits: [], oldIDs: [:], ownVisits: [:], stamp: "1765595800000-0000-b")
        let result = SyncEngine.reseal(input, space: space, keys: keys, knowledge: knowledge, maxRecordBytes: 1024)
        let again = result.groups.flatMap { $0 }
        #expect(again.map(\.id) == ["old", "pending", "damaged", "huge", "unseen"] && result.tooLarge == 1 && result.unknown == 1)
        #expect(again.map(\.ifCursor) == [1, 2, 4, 5, 6] && again.map(\.deleted) == [false, false, true, true, true])
        let opened = SyncEngine.open(again, space: space, keys: keys)
        #expect(opened.map(\.isVoid) == [false, false, true, true, true])

        let changed = bundle.finishRotation(space: space, next: second)
        #expect(changed)
        let finished = try #require(bundle.spaces[space])
        #expect(finished.dataKey == second && finished.dataKeyNext == nil && finished.dataKeysOld.isEmpty)
        #expect(finished.idKey == keys.idKeyNext && finished.idKeyNext == nil)
    }

    @Test func tombstoneVector() throws {
        let tombstone = try Self.vectors().value("tombstone")
        let record = try Self.vectors().value("record")
        let space = try tombstone.text("space"), collection = try tombstone.text("collection"), id = try tombstone.text("id")
        let aad = SyncCrypto.recordAAD(space: space, collection: collection, id: id)
        let tombstoneAAD = try tombstone.text("aad"), recordAAD = try record.text("aad")
        #expect(aad == Data(tombstoneAAD.utf8) && tombstoneAAD == recordAAD)
        let key = try b64(tombstone.text("dataKeyBase64"))
        let plaintext = Data(try tombstone.text("plaintext").utf8)
        let sealed = try SyncCrypto.seal(plaintext, key: key, aad: aad, nonce: try b64(tombstone.text("nonceBase64")))
        #expect(sealed.ciphertext == (try b64(tombstone.text("ciphertextBase64"))))
        let payload = try JSONValue.decode(plaintext)
        #expect(payload == SyncEngine.tombstone(try #require(payload["changed"]?.string)))
        // The engine opens it as an authentic deletion of that record.
        let keys = SyncSpaceKeys(dataKey: key, idKey: SyncCrypto.random(32))
        let envelope = SyncAPI.Envelope(space: space, collection: collection, id: id, nonce: sealed.nonce, ciphertext: sealed.ciphertext, deleted: true)
        #expect(SyncEngine.open([envelope], space: space, keys: keys).first?.payload?["deleted"]?.bool == true)
    }

    @Test func recordVector() throws {
        let record = try Self.vectors().value("record")
        let space = try record.text("space"), collection = try record.text("collection"), id = try record.text("id")
        let aad = SyncCrypto.recordAAD(space: space, collection: collection, id: id)
        #expect(aad == Data(try record.text("aad").utf8))
        let key = try b64(record.text("dataKeyBase64"))
        let plaintext = Data(try record.text("plaintext").utf8)
        let sealed = try SyncCrypto.seal(plaintext, key: key, aad: aad, nonce: try b64(record.text("nonceBase64")))
        #expect(sealed.ciphertext == (try b64(record.text("ciphertextBase64"))))
        #expect(try SyncCrypto.open(sealed, key: key, aad: aad) == plaintext)
        // Moved to another record id, it no longer opens.
        let moved = SyncCrypto.recordAAD(space: space, collection: "favourites", id: "other")
        #expect(throws: SyncCrypto.CryptoError.damaged) { try SyncCrypto.open(sealed, key: key, aad: moved) }
    }

    @Test func recordIDVectors() throws {
        for vector in try Self.vectors().list("recordIds") {
            let idKey = try b64(vector.text("idKeyBase64"))
            let collection = try vector.text("collection"), naturalKey = try vector.text("naturalKey")
            let message = collection + "\n" + naturalKey
            #expect(message == (try vector.text("hmacMessage")))
            let mac = HMAC<SHA256>.authenticationCode(for: Data(message.utf8), using: SymmetricKey(data: idKey))
            #expect(Data(mac) == (try hex(vector.text("hmacHex"))))
            #expect(SyncCrypto.recordID(idKey: idKey, collection: collection, naturalKey: naturalKey) == (try vector.text("recordId")))
        }
    }

    @Test func base32MatchesRFC4648() {
        #expect(SyncCrypto.base32(Data("foobar".utf8)) == "mzxw6ytboi")
        #expect(SyncCrypto.base32(Data("f".utf8)) == "my")
        #expect(SyncCrypto.base32(Data()) == "")
    }

    @Test func clockFormatAndCompare() throws {
        let hlc = try Self.vectors().value("hlc")
        for vector in try hlc.list("format") {
            let stamp = SyncClock.Stamp(millis: try vector.number("millis"), counter: Int(try vector.number("counter")),
                                        device: try vector.text("device"))
            #expect(stamp.text == (try vector.text("stamp")))
            #expect(SyncClock.Stamp(try vector.text("stamp")) == stamp)
        }
        for vector in try hlc.list("compare") {
            let a = try vector.text("a"), b = try vector.text("b")
            let result = a < b ? -1 : (a == b ? 0 : 1)
            #expect(Int64(result) == (try vector.number("result")))
        }
        #expect(SyncClock.Stamp("176559570000-0000-x") == nil)
        #expect(SyncClock.Stamp("1765595700000-00a0-x") == nil)
        #expect(SyncClock.Stamp("1765595700000-0000-") == nil)
        #expect(SyncClock.Stamp("") == nil)
        #expect(SyncClock.Stamp("--") == nil)
    }

    @Test func clockTicks() throws {
        for vector in try Self.vectors().value("hlc").list("tick") {
            var clock = SyncClock(device: try vector.text("device"), last: try vector.text("last"))
            if let received = vector["received"]?.string { clock.receive(received) }
            #expect(clock.tick(now: try vector.number("nowMillis")) == (try vector.text("next")))
        }
        var fresh = SyncClock(device: "d")
        #expect(fresh.tick(now: 5) == "0000000000005-0000-d")
    }

    @Test func urlNormalisation() throws {
        for vector in try Self.vectors().list("urlNormalisation") {
            let input = try vector.text("input")
            #expect(SyncCrypto.normalisedURL(input) == (try vector.text("normalised")), "\(input)")
        }
        #expect(SyncCrypto.normalisedURL("ftp://example.com/") == nil)
        #expect(SyncCrypto.normalisedURL("https://") == nil)
        #expect(SyncCrypto.normalisedURL("https://:") == nil)
        #expect(SyncCrypto.normalisedURL("") == nil)
    }

    @Test func spkiOfACertificate() throws {
        // A self-signed P-256 certificate; the pin was computed with
        // `openssl x509 -pubkey -noout | openssl pkey -pubin -outform der | shasum -a 256`.
        let der = try #require(Data(base64Encoded: Self.certificateBase64))
        let certificate = try #require(SecCertificateCreateWithData(nil, der as CFData))
        #expect(SyncCertificate(certificate)?.spkiSHA256 == Self.certificateSPKI)
        // Truncated or nonsense DER is refused, never read past its end.
        #expect(SyncCertificate.subjectPublicKeyInfo(of: Data([0x30, 0x03, 0x02, 0x01])) == nil)
        #expect(SyncCertificate.subjectPublicKeyInfo(of: Data()) == nil)
        #expect(SyncCertificate.subjectPublicKeyInfo(of: Data([0x30, 0x84, 0xff, 0xff, 0xff, 0xff])) == nil)
        for cut in stride(from: 0, to: der.count, by: 7) {
            #expect(SyncCertificate.subjectPublicKeyInfo(of: der.prefix(cut)) == nil)
        }
    }

    @Test func serverAddressesArePlainHTTPSOnly() throws {
        #expect(try SyncServerAddress.parse("nas.local:8443").absoluteString == "https://nas.local:8443/")
        #expect(try SyncServerAddress.parse("https://Sync.Example.com/").absoluteString == "https://sync.example.com/")
        #expect(try SyncServerAddress.parse("https://example.com:443/sync").absoluteString == "https://example.com/sync/")
        #expect(throws: SyncError.insecureAddress) { try SyncServerAddress.parse("http://nas.local:8443") }
        #expect(throws: SyncError.invalidAddress) { try SyncServerAddress.parse("https://user:pw@nas.local/") }
        #expect(throws: SyncError.invalidAddress) { try SyncServerAddress.parse("https://nas.local/?x=1") }
        #expect(SyncServerAddress.parsePin("sha256/" + String(repeating: "ab", count: 32)) == String(repeating: "ab", count: 32))
        #expect(SyncServerAddress.parsePin("AB:CD") == nil)
        let link = SyncInviteLink("saker-sync://join?server=https://nas.local:8443&invite=ABCD-EFGH-JKLM-NPQR&pin=sha256/" + String(repeating: "0f", count: 32))
        #expect(link?.server.absoluteString == "https://nas.local:8443/")
        #expect(link?.invite == "ABCD-EFGH-JKLM-NPQR")
        #expect(link?.pin == String(repeating: "0f", count: 32))
        #expect(SyncInviteLink("saker-sync://join?server=http://nas.local&invite=X") == nil)
        #expect(SyncInviteLink("saker-sync://join?server=https://nas.local&invite=X&pin=nothex") == nil)
    }

    static let certificateBase64 = "MIIBijCCAS+gAwIBAgIUTuqC+wbyexASomJmrbNF5bJ5+YQwCgYIKoZIzj0EAwIwGjEYMBYGA1UEAwwPc2FrZXItc3luYy10ZXN0MB4XDTI2MTIxMzE1NDE1M1oXDTM2MTIxMDE1NDE1M1owGjEYMBYGA1UEAwwPc2FrZXItc3luYy10ZXN0MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEUuCtra8SzlvrGkoD9kcRJ90jbjRRMfA52t1yWRM/cg+L8Yy8jQY3mmGUSgkyIzjaORkILLLp9zdAwzq/mTQdq6NTMFEwHQYDVR0OBBYEFCFxfXSOgQvX0PirfoS/Twc+LochMB8GA1UdIwQYMBaAFCFxfXSOgQvX0PirfoS/Twc+LochMA8GA1UdEwEB/wQFMAMBAf8wCgYIKoZIzj0EAwIDSQAwRgIhAKRLGbe7zDP03zc1Duzs5w/sIzHFP7Z/1/ULW1g7bYlHAiEA7CZlThOoXClgZVwIUzaJMoh5X431Avi+E5mgpPSX2GM="
    static let certificateSPKI = "226afbdddb5dc3b28e32fe664bc014a58190b3c925af0e7d3b9c4b557d8347d2"

    static let vectorsJSON = #"""
{
  "spec": "docs/sync/saker-sync-v1.md",
  "notes": [
    "Fixed nonces and salts are for these vectors only. Real clients MUST use random ones.",
    "stretched = Argon2id(UTF-8(NFC(passphrase)), salt, memory, iterations, parallelism, 32); masterKey and authKey are HKDF-SHA256 with an empty salt.",
    "passphraseNfcUtf8Hex is the exact Argon2id input. The 'nfc' case's passphrase is typed with a combining accent (e + U+0301); NFC turns it into U+00E9.",
    "Ciphertexts include the 16-byte GCM tag at the end. The bundle, record and tombstone plaintexts are the exact UTF-8 bytes encrypted.",
    "The bundle's revision is inside its plaintext and equals the revision stored beside it. A tombstone is a deletion's payload, sealed with the record's key and AAD.",
    "Record ids: base32 (RFC 4648 alphabet) of the HMAC, lower case, no padding, first 26 characters.",
    "HLC stamps compare as strings. A local change at time now: if now is later than last's millisecond, (now, 0); otherwise (last's millisecond, counter + 1); a counter past 9999 moves to the next millisecond. On receiving, last = max(last, received) first.",
    "URL normalisation: scheme and host lower case, default port removed, fragment removed, an empty path becomes '/', path and query otherwise unchanged."
  ],
  "kdf": [
    {
      "name": "default parameters",
      "passphrase": "correct horse battery staple",
      "passphraseNfcUtf8Hex": "636f727265637420686f727365206261747465727920737461706c65",
      "saltBase64": "AAECAwQFBgcICQoLDA0ODw==",
      "memoryKiB": 65536,
      "iterations": 3,
      "parallelism": 1,
      "stretchedHex": "0d1a3c6523c8f06e4e0af9c515aa5b5448cfebd6838f2d52c3d8b6ef8ddc3c2e",
      "masterKeyHex": "1346d27d0bd658724460ddcb0081de7e6db3e5428c37f2c638f0a68057738402",
      "authKeyHex": "e6a5d86f1d4e2bc5655ffb5ca7846395db7192b87c43f7964a41d07054e38253",
      "authKeyBase64": "5qXYbx1OK8VlX/tcp4Rjldtxkrh8Q/eWSkHQcFTjglM="
    },
    {
      "name": "nfc",
      "passphrase": "Café au lait, s'il vous plaît",
      "passphraseNfcUtf8Hex": "436166c3a9206175206c6169742c207327696c20766f757320706c61c3ae74",
      "saltBase64": "EBESExQVFhcYGRobHB0eHw==",
      "memoryKiB": 65536,
      "iterations": 3,
      "parallelism": 1,
      "stretchedHex": "806eb65b70ca8c5725fe4c23fc815f7a62e737297dff8db8e7870a7da89a96c1",
      "masterKeyHex": "349e99eca9e7c5caa5516c74f1724c55ad6a93bb2092af017f1c4f6061640546",
      "authKeyHex": "bffc440f645a975d470d4b97121f11aeae302d043f61391ed43a41f9a9bc934a",
      "authKeyBase64": "v/xED2Ral11HDUuXEh8Rrq4wLQQ/YTke1DpB+am8k0o="
    },
    {
      "name": "stronger parameters",
      "passphrase": "twelve chars",
      "passphraseNfcUtf8Hex": "7477656c7665206368617273",
      "saltBase64": "ICEiIyQlJicoKSorLC0uLw==",
      "memoryKiB": 98304,
      "iterations": 4,
      "parallelism": 1,
      "stretchedHex": "046a1ea215f1b04526613d6f46bd4011a86cc0628211f2461aac8dab2d1d75e0",
      "masterKeyHex": "87a364bed89c0c9d159dd719a310667a70e713e4c5c987fad114cb0541512560",
      "authKeyHex": "9ad8f3ae0a4e37d607a75f634d5760f2814f29cb4b16fda7e8f308fc2e70dbd9",
      "authKeyBase64": "mtjzrgpON9YHp19jTVdg8oFPKctLFv2n6PMI/C5w29k="
    }
  ],
  "bundle": {
    "masterKeyHex": "1346d27d0bd658724460ddcb0081de7e6db3e5428c37f2c638f0a68057738402",
    "nonceBase64": "oKGio6Slpqeoqaqr",
    "aad": "saker-sync v1 bundle",
    "plaintext": "{\"revision\":1,\"spaces\":{\"8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b\":{\"dataKey\":\"QEFCQ0RFRkdISUpLTE1OT1BRUlNUVVZXWFlaW1xdXl8=\",\"idKey\":\"gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=\"}},\"v\":1}",
    "ciphertextBase64": "j4g2TSYGLkaKCkLrTVCQKyX79r8z8WO2l6Hbw/5TMdM763324yYCOQpw49EFIKO1h6hYpOhQUjr8X4Pe3/O3Q5M60fjvA9IpxrjXjMFQc2ZmV8CMsyzM/9RjBEh6nkfUOon7a1gBAdcFUcHuOMbfnDDRsUrWlIOxbGxhaA6SWNR9V9Q5TKqKVLfHvscGFPS2ZpUoxj6jbzUQDWvOtmDJ3XerwK7k4yLM8zlMg76un+Ekix2Oy0yGiey5aZRmW2LWF7eqsx/I42U="
  },
  "record": {
    "dataKeyBase64": "QEFCQ0RFRkdISUpLTE1OT1BRUlNUVVZXWFlaW1xdXl8=",
    "space": "8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b",
    "collection": "favourites",
    "id": "3f2a1b0c-4d5e-4f60-8172-93a4b5c6d7e8",
    "aad": "saker-sync v1|8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b|favourites|3f2a1b0c-4d5e-4f60-8172-93a4b5c6d7e8",
    "nonceBase64": "wMHCw8TFxsfIycrL",
    "plaintext": "{\"v\":1,\"changed\":\"1765595700000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d\",\"title\":\"WebKit\",\"url\":\"https://webkit.org/\",\"folder\":\"Development/Web\",\"position\":\"a0V\"}",
    "ciphertextBase64": "JGZG7ECrEckX0UVYzMbG76XXb2boGxsxyYQDXBhKSmu0BmO33MIl39tRQHB/EHFWW+JlAWBLQ2WP0EYVxDiEYGmevmbyYBUVxCvIXOBKtki7vauNyEhJGQ73+Ahdq4hty4n7xGMFV/X6pZG6gmMxWAc2DRC4rwg5tg1PJPUtZ+8yReV8UZByxBj1hp5usOhNZA7nN3BHknL0RS4TzoUZ7MZyJOLXekiEsx/m8nEV6gMW2yyW"
  },
  "tombstone": {
    "dataKeyBase64": "QEFCQ0RFRkdISUpLTE1OT1BRUlNUVVZXWFlaW1xdXl8=",
    "space": "8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b",
    "collection": "favourites",
    "id": "3f2a1b0c-4d5e-4f60-8172-93a4b5c6d7e8",
    "aad": "saker-sync v1|8b0e3f5a-6c1d-4e2b-9a7f-0c1d2e3f4a5b|favourites|3f2a1b0c-4d5e-4f60-8172-93a4b5c6d7e8",
    "nonceBase64": "0NHS09TV1tfY2drb",
    "plaintext": "{\"v\":1,\"changed\":\"1765595800000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d\",\"deleted\":true}",
    "ciphertextBase64": "pO6g9cxmyXGSI0vhxyiBWJaD7YFyFA/S6XqyfLd+9lZUqAgbaNoXhMSuZp3HMUPAUJDNKd7vXy4c1GCCkmHua/i6OvRRpj5RItUW/+CMgpqaiSAl9dAKChE1/lm72j2bwddOqPEmf9tGMA=="
  },
  "recordIds": [
    {
      "idKeyBase64": "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=",
      "collection": "readingList",
      "naturalKey": "https://webkit.org/blog/",
      "hmacMessage": "readingList\nhttps://webkit.org/blog/",
      "hmacHex": "0eb630d5de9719d62960f6f2e9ba50c64a34801ff2d4f9c1e2ad7b4dc7212dfd",
      "recordId": "b23dbvo6s4m5mkla63zotosqyz"
    },
    {
      "idKeyBase64": "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=",
      "collection": "settings",
      "naturalKey": "search.provider",
      "hmacMessage": "settings\nsearch.provider",
      "hmacHex": "5c0ec8872409eff2fc1ec197539356a551e7ebc61650abeb9f3387daed727045",
      "recordId": "lqhmrbzebhx7f7a6yglvhe2wuv"
    },
    {
      "idKeyBase64": "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=",
      "collection": "settings",
      "naturalKey": "history-clear",
      "hmacMessage": "settings\nhistory-clear",
      "hmacHex": "00301329c6e4b82af3298f7f5a5f21b4dd9b61b86facd4a26cc0dd551a558fb2",
      "recordId": "aaybgkog4s4cv4zjr57vuxzbwt"
    },
    {
      "idKeyBase64": "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=",
      "collection": "extensions",
      "naturalKey": "firefox:{d634138d-c276-4fc8-924b-40a0ea21d284}",
      "hmacMessage": "extensions\nfirefox:{d634138d-c276-4fc8-924b-40a0ea21d284}",
      "hmacHex": "01a52d4f7857a416776cc00f1500adf345a957cde64f343ad29f9e4224c294fc",
      "recordId": "agss2t3yk6sbm53myahrkafn6n"
    },
    {
      "idKeyBase64": "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=",
      "collection": "extensions",
      "naturalKey": "safari:com.example.SafariExtension",
      "hmacMessage": "extensions\nsafari:com.example.SafariExtension",
      "hmacHex": "6f3581894b8baab8b20003aee7b73e507777e2448cb56bafba2b2bd90edb21d4",
      "recordId": "n42ydcklrovlrmqaaoxopnz6kb"
    },
    {
      "idKeyBase64": "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=",
      "collection": "profile",
      "naturalKey": "profile",
      "hmacMessage": "profile\nprofile",
      "hmacHex": "a40fe5cd96571eb911912704d246eafba55543ff292a9396fdd84e138a8cce20",
      "recordId": "uqh6ltmwk4plsemre4cnerxk7o"
    },
    {
      "idKeyBase64": "gIGCg4SFhoeIiYqLjI2Oj5CRkpOUlZaXmJmam5ydnp8=",
      "collection": "tabs",
      "naturalKey": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
      "hmacMessage": "tabs\nd3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
      "hmacHex": "a745782e5cab9c5b46924745b051d4c6336fbd065435dc0b976825657febde3f",
      "recordId": "u5cxqls4voofwrusi5c3auouyy"
    }
  ],
  "hlc": {
    "format": [
      {
        "millis": 1765595700000,
        "counter": 0,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "stamp": "1765595700000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "millis": 1765595700000,
        "counter": 17,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "stamp": "1765595700000-0017-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "millis": 946684800000,
        "counter": 9999,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "stamp": "0946684800000-9999-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "millis": 1,
        "counter": 1,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "stamp": "0000000000001-0001-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      }
    ],
    "compare": [
      {
        "a": "1765595700000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "b": "1765595700001-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "result": -1
      },
      {
        "a": "1765595700000-0002-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "b": "1765595700000-0010-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "result": -1
      },
      {
        "a": "1765595700000-0001-0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
        "b": "1765595700000-0001-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "result": -1
      },
      {
        "a": "1765595700000-0001-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "b": "1765595700000-0001-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "result": 0
      },
      {
        "a": "0999999999999-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "b": "1000000000000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "result": -1
      },
      {
        "a": "1765595700000-9999-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "b": "1765595700001-0000-0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
        "result": -1
      }
    ],
    "tick": [
      {
        "last": "1765595700000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "nowMillis": 1765595700500,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "next": "1765595700500-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "last": "1765595700000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "nowMillis": 1765595700000,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "next": "1765595700000-0001-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "last": "1765595700000-0003-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "nowMillis": 1765595600000,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "next": "1765595700000-0004-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "last": "1765595700000-9999-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "nowMillis": 1765595700000,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "next": "1765595700001-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "last": "1765595700000-0000-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "received": "1765595900000-0004-0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
        "nowMillis": 1765595800000,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "next": "1765595900000-0005-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      },
      {
        "last": "1765595700000-0005-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "received": "1765595600000-0000-0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
        "nowMillis": 1765595700000,
        "device": "d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
        "next": "1765595700000-0006-d3c1a2b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
      }
    ]
  },
  "urlNormalisation": [
    {
      "input": "HTTPS://WebKit.ORG/",
      "normalised": "https://webkit.org/"
    },
    {
      "input": "https://webkit.org",
      "normalised": "https://webkit.org/"
    },
    {
      "input": "https://Example.COM:443/Path/Page.html?Q=Upper#Section",
      "normalised": "https://example.com/Path/Page.html?Q=Upper"
    },
    {
      "input": "http://example.com:80",
      "normalised": "http://example.com/"
    },
    {
      "input": "http://example.com:8080/a#",
      "normalised": "http://example.com:8080/a"
    },
    {
      "input": "https://example.com:80/",
      "normalised": "https://example.com:80/"
    },
    {
      "input": "https://example.com?q=1",
      "normalised": "https://example.com/?q=1"
    },
    {
      "input": "https://example.com/a%20b?x=%2F&y=1#top",
      "normalised": "https://example.com/a%20b?x=%2F&y=1"
    },
    {
      "input": "https://[2001:DB8::1]:443/x",
      "normalised": "https://[2001:db8::1]/x"
    },
    {
      "input": "https://[2001:db8::1]:8443",
      "normalised": "https://[2001:db8::1]:8443/"
    },
    {
      "input": "https://xn--bcher-kva.example/",
      "normalised": "https://xn--bcher-kva.example/"
    }
  ],
  "encoding": {
    "hex": "lower-case hex",
    "base64": "standard alphabet with padding (RFC 4648 section 4)"
  },
  "generatedBy": "go run ./cmd/vectors (saker-sync-server)"
}
"""#
}
