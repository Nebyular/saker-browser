import CryptoKit
import Foundation
import Security
import Synchronization

/// The Saker Sync Server's HTTP API (saker-sync-server: docs/sync/saker-sync-v1.md, section 7). HTTPS only. A server whose certificate
/// macOS doesn't trust is reached only through a pin the user confirmed: the SHA-256 of the certificate's
/// SubjectPublicKeyInfo. Nothing here accepts an unchecked certificate.
final class SyncClient: Sendable {
    let server: SyncServerAddress
    let token: String?
    private let session: URLSession
    private let trust: TrustDelegate

    init(server: SyncServerAddress, token: String? = nil) {
        self.server = server
        self.token = token
        trust = TrustDelegate(pin: server.pin)
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieAcceptPolicy = .never
        configuration.httpShouldSetCookies = false
        configuration.urlCache = nil
        configuration.timeoutIntervalForRequest = 60
        configuration.httpAdditionalHeaders = ["User-Agent": "Saker/\(SakerVersion.number) (macos)"]
        if let extra = Self.testProtocols.withLock({ $0 }) { configuration.protocolClasses = extra + (configuration.protocolClasses ?? []) }
        session = URLSession(configuration: configuration, delegate: trust, delegateQueue: nil)
    }

    deinit { session.finishTasksAndInvalidate() }

    func with(token: String?) -> SyncClient { SyncClient(server: server, token: token) }

    /// Tests only: URL protocols that answer for made-up `.stub.test` hosts. Nil in the app.
    static let testProtocols = Mutex<[AnyClass]?>(nil)

    // MARK: Requests

    private func request(_ method: String, _ path: String, query: [URLQueryItem] = [], body: (any Encodable)? = nil,
                         authorised: Bool = true) throws -> URLRequest {
        guard var parts = URLComponents(url: server.url.appendingPathComponent(path), resolvingAgainstBaseURL: false) else {
            throw SyncError.invalidAddress
        }
        if !query.isEmpty { parts.queryItems = query }
        guard let url = parts.url else { throw SyncError.invalidAddress }
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.httpShouldHandleCookies = false
        if let body {
            request.httpBody = try JSONEncoder().encode(body)
            request.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
        }
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        if authorised {
            guard let token else { throw SyncError.signedOut }
            request.setValue("Bearer " + token, forHTTPHeaderField: "Authorization")
        }
        return request
    }

    /// The most Saker reads of a response: a page of records (at most the server's batch limit, 64 MiB, of ciphertext
    /// in base64, plus envelopes), the key bundle (at most a record's 16 MiB), anything else, and an error's body, which
    /// is only read for a short message.
    static let recordsResponseLimit = 96 << 20
    static let bundleResponseLimit = 24 << 20
    static let responseLimit = 1 << 20
    static let errorResponseLimit = 16 << 10
    /// The longest line of the change notification stream; its events are a few dozen bytes.
    static let eventLineLimit = 4096

    /// Sends a request and reads at most `limit` bytes of a successful response (an error's, `errorResponseLimit`).
    /// Redirects are refused (`TrustDelegate`), so the token only ever goes to the server's own address.
    private func send(_ request: URLRequest, limit: Int = SyncClient.responseLimit) async throws -> (Data, HTTPURLResponse) {
        do {
            let (bytes, response) = try await session.bytes(for: request)
            guard let http = response as? HTTPURLResponse else { throw SyncError.badResponse }
            let success = (200..<300).contains(http.statusCode)
            let cap = success ? limit : Self.errorResponseLimit
            if success, http.expectedContentLength > Int64(cap) {
                bytes.task.cancel()
                throw SyncError.tooMuchData
            }
            var buffer: [UInt8] = []
            buffer.reserveCapacity(Int(min(max(http.expectedContentLength, 0), Int64(cap))))
            for try await byte in bytes {
                guard buffer.count < cap else {
                    bytes.task.cancel()
                    if success { throw SyncError.tooMuchData }
                    break
                }
                buffer.append(byte)
            }
            return (Data(buffer), http)
        } catch let error as SyncError {
            throw error
        } catch {
            if let refused = trust.takeRefusal() { throw refused }
            throw SyncError.transport(error.localizedDescription)
        }
    }

    private func call<Response: Decodable>(_ request: URLRequest, expect: Set<Int> = [200], limit: Int = SyncClient.responseLimit,
                                           as type: Response.Type) async throws -> Response {
        let (data, response) = try await send(request, limit: limit)
        guard expect.contains(response.statusCode) else { throw SyncError.from(status: response.statusCode, data: data, response: response) }
        do {
            return try JSONDecoder().decode(type, from: data)
        } catch {
            throw SyncError.badResponse
        }
    }

    private func callEmpty(_ request: URLRequest, expect: Set<Int> = [204, 200]) async throws {
        let (data, response) = try await send(request)
        guard expect.contains(response.statusCode) else { throw SyncError.from(status: response.statusCode, data: data, response: response) }
    }

    // MARK: API

    /// Section 7.2. Refuses a server that doesn't speak protocol 1.
    func info() async throws -> SyncAPI.Info {
        let info = try await call(try request("GET", "v1/info", authorised: false), as: SyncAPI.Info.self)
        guard info.protocol.contains(1) else { throw SyncError.unsupportedServer }
        return info
    }

    func prelogin(username: String) async throws -> SyncAPI.KDF {
        struct Body: Encodable { var username: String }
        struct Response: Decodable { var kdf: SyncAPI.KDF }
        return try await call(try request("POST", "v1/prelogin", body: Body(username: username), authorised: false), as: Response.self).kdf
    }

    func createAccount(_ body: SyncAPI.NewAccount) async throws -> SyncAPI.Session {
        try await call(try request("POST", "v1/accounts", body: body, authorised: false), expect: [201, 200], as: SyncAPI.Session.self)
    }

    func signIn(username: String, authKey: Data, deviceName: String) async throws -> SyncAPI.Session {
        struct Body: Encodable { var username: String; var authKey: Data; var deviceName: String; var platform = "macos" }
        return try await call(try request("POST", "v1/sessions", body: Body(username: username, authKey: authKey, deviceName: deviceName),
                                          authorised: false), as: SyncAPI.Session.self)
    }

    func signOut() async throws {
        try await callEmpty(try request("DELETE", "v1/sessions/current"))
    }

    func changePassphrase(_ body: SyncAPI.PassphraseChange) async throws -> Int64 {
        struct Response: Decodable { var revision: Int64 }
        return try await call(try request("POST", "v1/account/passphrase", body: body), as: Response.self).revision
    }

    func deleteSpace(_ space: String) async throws {
        try await callEmpty(try request("DELETE", "v1/spaces/" + space))
    }

    func devices() async throws -> [SyncAPI.Device] {
        try await call(try request("GET", "v1/devices"), as: [SyncAPI.Device].self)
    }

    func removeDevice(_ id: String) async throws {
        guard id.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") }) else { throw SyncError.badResponse }
        try await callEmpty(try request("DELETE", "v1/devices/" + id))
    }

    func bundle() async throws -> SyncAPI.Bundle {
        try await call(try request("GET", "v1/bundle"), limit: Self.bundleResponseLimit, as: SyncAPI.Bundle.self)
    }

    /// Stores the bundle as `revision` (the current one plus 1). A conflict throws `bundleConflict` with the
    /// server's current bundle.
    func putBundle(_ bundle: SyncAPI.Bundle) async throws -> SyncAPI.Bundle {
        try await call(try request("PUT", "v1/bundle", body: bundle), limit: Self.bundleResponseLimit, as: SyncAPI.Bundle.self)
    }

    func records(since cursor: Int64, space: String?, limit: Int = 500) async throws -> SyncAPI.RecordsPage {
        var query = [URLQueryItem(name: "since", value: String(cursor)), URLQueryItem(name: "limit", value: String(limit))]
        if let space { query.append(URLQueryItem(name: "space", value: space)) }
        return try await call(try request("GET", "v1/records", query: query), limit: Self.recordsResponseLimit, as: SyncAPI.RecordsPage.self)
    }

    /// Sends records encrypted with the keys of bundle `bundleRevision`. If the bundle has changed since, nothing is
    /// stored and `staleBundle` is thrown (spec 7.7).
    func post(_ records: [SyncAPI.Envelope], bundleRevision: Int64) async throws -> Int64 {
        struct Body: Encodable { var records: [SyncAPI.Envelope]; var bundleRevision: Int64 }
        struct Response: Decodable { var cursor: Int64 }
        return try await call(try request("POST", "v1/records", body: Body(records: records, bundleRevision: bundleRevision)),
                              as: Response.self).cursor
    }

    /// Section 7.8: yields each change's cursor until the stream ends (the server closes it after an hour).
    func events() async throws -> AsyncThrowingStream<Int64, any Error> {
        var request = try request("GET", "v1/events")
        request.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        // The server sends a comment every 30 seconds; more than 90 seconds of silence means the stream is gone.
        request.timeoutInterval = 90
        let bytes: URLSession.AsyncBytes, response: URLResponse
        do {
            (bytes, response) = try await session.bytes(for: request)
        } catch {
            if let refused = trust.takeRefusal() { throw refused }
            throw SyncError.transport(error.localizedDescription)
        }
        guard let http = response as? HTTPURLResponse else { throw SyncError.badResponse }
        guard http.statusCode == 200 else {
            var data = Data()
            for try await byte in bytes.prefix(Self.errorResponseLimit) { data.append(byte) }
            throw SyncError.from(status: http.statusCode, data: data, response: http)
        }
        return AsyncThrowingStream { continuation in
            let task = Task {
                do {
                    struct Changed: Decodable { var cursor: Int64 }
                    // Lines are read by hand, so a server can't send one without end.
                    var line: [UInt8] = []
                    for try await byte in bytes {
                        if byte == UInt8(ascii: "\n") {
                            if line.starts(with: Array("data:".utf8)),
                               let changed = try? JSONDecoder().decode(Changed.self, from: Data(line.dropFirst(5))) {
                                continuation.yield(changed.cursor)
                            }
                            line.removeAll(keepingCapacity: true)
                        } else if byte != UInt8(ascii: "\r") {
                            guard line.count < Self.eventLineLimit else { throw SyncError.badResponse }
                            line.append(byte)
                        }
                    }
                    continuation.finish()
                } catch {
                    continuation.finish(throwing: error)
                }
            }
            continuation.onTermination = { _ in task.cancel() }
        }
    }

    // MARK: Certificate

    /// Connects once and reports the certificate the server presents and whether macOS trusts it, for the user to
    /// confirm before pinning. Never sends anything but `GET /v1/info`.
    static func inspect(_ url: URL) async throws -> (certificate: SyncCertificate, trusted: Bool, info: SyncAPI.Info?) {
        let probe = SyncClient(server: SyncServerAddress(url: url, pin: nil))
        do {
            let info = try await probe.info()
            guard let seen = probe.trust.lastSeen() else { throw SyncError.badResponse }
            return (seen, true, info)
        } catch SyncError.untrustedCertificate(let certificate) {
            return (certificate, false, nil)
        }
    }
}

/// Where the server is, and the certificate pin when the user confirmed a certificate macOS doesn't trust.
struct SyncServerAddress: Codable, Equatable, Sendable {
    var url: URL
    /// Lower-case hex SHA-256 of the leaf certificate's SubjectPublicKeyInfo.
    var pin: String?

    /// An `https://` address with a host, and nothing after the path. Plain http is refused (section 7.1).
    static func parse(_ text: String) throws -> URL {
        var text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if !text.contains("://") { text = "https://" + text }
        guard let parts = URLComponents(string: text), let scheme = parts.scheme?.lowercased() else { throw SyncError.invalidAddress }
        guard scheme == "https" else { throw SyncError.insecureAddress }
        guard let host = parts.host, !host.isEmpty, parts.user == nil, parts.password == nil, parts.query == nil,
              parts.fragment == nil else { throw SyncError.invalidAddress }
        var clean = URLComponents()
        clean.scheme = "https"
        clean.host = host.lowercased()
        clean.port = parts.port == 443 ? nil : parts.port
        var path = parts.path
        if !path.hasSuffix("/") { path += "/" }
        clean.path = path
        guard let url = clean.url else { throw SyncError.invalidAddress }
        return url
    }

    /// The pin from an invite link (`sha256/<hex>`) or typed hex, with or without colons.
    static func parsePin(_ text: String) -> String? {
        var hex = text.trimmingCharacters(in: .whitespaces).lowercased()
        if hex.hasPrefix("sha256/") { hex.removeFirst(7) }
        hex = hex.replacingOccurrences(of: ":", with: "").replacingOccurrences(of: " ", with: "")
        return hex.count == 64 && hex.allSatisfy(\.isHexDigit) ? hex : nil
    }
}

/// A `saker-sync://join?server=…&invite=…[&pin=sha256/…]` invite link (section 10.1).
struct SyncInviteLink: Equatable, Sendable {
    var server: URL
    var invite: String
    var pin: String?

    init?(_ text: String) {
        guard let parts = URLComponents(string: text.trimmingCharacters(in: .whitespacesAndNewlines)),
              parts.scheme?.lowercased() == "saker-sync", parts.host == "join" || parts.path == "join" || parts.path == "//join",
              let items = parts.queryItems,
              let serverText = items.first(where: { $0.name == "server" })?.value,
              let server = try? SyncServerAddress.parse(serverText),
              let invite = items.first(where: { $0.name == "invite" })?.value, !invite.isEmpty else { return nil }
        self.server = server
        self.invite = invite
        if let pinText = items.first(where: { $0.name == "pin" })?.value {
            guard let pin = SyncServerAddress.parsePin(pinText) else { return nil }
            self.pin = pin
        }
    }
}

/// The certificate a server presented.
struct SyncCertificate: Equatable, Sendable {
    /// Lower-case hex SHA-256 of the SubjectPublicKeyInfo: what Saker pins and the server's admin pages show.
    var spkiSHA256: String
    var subject: String
    var validUntil: Date?

    /// The pin in groups of four, easier to compare by eye.
    var grouped: String {
        stride(from: 0, to: spkiSHA256.count, by: 4).map { start in
            let begin = spkiSHA256.index(spkiSHA256.startIndex, offsetBy: start)
            return String(spkiSHA256[begin..<spkiSHA256.index(begin, offsetBy: min(4, spkiSHA256.count - start))])
        }.joined(separator: " ")
    }

    init(spkiSHA256: String, subject: String, validUntil: Date?) {
        self.spkiSHA256 = spkiSHA256
        self.subject = subject
        self.validUntil = validUntil
    }

    init?(_ certificate: SecCertificate) {
        guard let spki = Self.subjectPublicKeyInfo(of: SecCertificateCopyData(certificate) as Data) else { return nil }
        spkiSHA256 = SHA256.hash(data: spki).map { String(format: "%02x", $0) }.joined()
        subject = SecCertificateCopySubjectSummary(certificate) as String? ?? "Unknown"
        validUntil = SecCertificateCopyNotValidAfterDate(certificate) as Date?
    }

    /// The DER SubjectPublicKeyInfo of an X.509 certificate: the seventh element of tbsCertificate, counting the
    /// optional `[0]` version.
    static func subjectPublicKeyInfo(of der: Data) -> Data? {
        let bytes = [UInt8](der)
        /// (tag, start of the whole element, start of its content, end)
        func element(at index: Int) -> (tag: UInt8, start: Int, content: Int, end: Int)? {
            guard index + 2 <= bytes.count else { return nil }
            let tag = bytes[index]
            var length = Int(bytes[index + 1]), content = index + 2
            if length & 0x80 != 0 {
                let count = length & 0x7f
                guard (1...4).contains(count), content + count <= bytes.count else { return nil }
                length = 0
                for i in 0..<count { length = (length << 8) | Int(bytes[content + i]) }
                content += count
            }
            guard content + length <= bytes.count else { return nil }
            return (tag, index, content, content + length)
        }
        guard let certificate = element(at: 0), certificate.tag == 0x30,
              let tbs = element(at: certificate.content), tbs.tag == 0x30 else { return nil }
        var index = tbs.content
        guard let first = element(at: index) else { return nil }
        if first.tag == 0xa0 { index = first.end }
        // serialNumber, signature, issuer, validity, subject
        for _ in 0..<5 {
            guard let skipped = element(at: index), skipped.end <= tbs.end else { return nil }
            index = skipped.end
        }
        guard let spki = element(at: index), spki.tag == 0x30, spki.end <= tbs.end else { return nil }
        return Data(bytes[spki.start..<spki.end])
    }
}

/// Server trust: macOS's own evaluation, or, when a pin is set, the pinned key only.
private final class TrustDelegate: NSObject, URLSessionTaskDelegate, Sendable {
    let pin: String?
    private let state = Mutex<(seen: SyncCertificate?, refusal: SyncError?)>((nil, nil))

    init(pin: String?) { self.pin = pin }

    func lastSeen() -> SyncCertificate? { state.withLock { $0.seen } }

    func takeRefusal() -> SyncError? {
        state.withLock { value in
            defer { value.refusal = nil }
            return value.refusal
        }
    }

    /// Redirects are never followed: the request (and its token) goes to the server's address and nowhere else. The
    /// redirect itself comes back as an error.
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest) async -> URLRequest? {
        nil
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge)
        async -> (URLSession.AuthChallengeDisposition, URLCredential?) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust else { return (.performDefaultHandling, nil) }
        guard let leaf = (SecTrustCopyCertificateChain(trust) as? [SecCertificate])?.first,
              let certificate = SyncCertificate(leaf) else { return (.cancelAuthenticationChallenge, nil) }
        state.withLock { $0.seen = certificate }
        if let pin {
            // Pinned: only that key, whether or not macOS also trusts the certificate.
            guard certificate.spkiSHA256 == pin else {
                state.withLock { $0.refusal = .certificateChanged(certificate) }
                return (.cancelAuthenticationChallenge, nil)
            }
            return (.useCredential, URLCredential(trust: trust))
        }
        guard SecTrustEvaluateWithError(trust, nil) else {
            state.withLock { $0.refusal = .untrustedCertificate(certificate) }
            return (.cancelAuthenticationChallenge, nil)
        }
        return (.performDefaultHandling, nil)
    }
}

// MARK: Wire types

enum SyncAPI {
    struct Info: Codable, Equatable, Sendable {
        struct Limits: Codable, Equatable, Sendable {
            var recordBytes = 262_144
            var batchRecords = 500
            var batchBytes = 4_194_304
            var accountBytes = 1_073_741_824
        }
        var server: String
        var version: String
        var `protocol`: [Int]
        var registration: String
        var limits: Limits
    }

    struct KDF: Codable, Equatable, Sendable {
        var salt: Data
        var memory: Int
        var iterations: Int
    }

    struct Bundle: Codable, Equatable, Sendable {
        var nonce: Data
        var ciphertext: Data
        var revision: Int64?
    }

    struct NewAccount: Encodable, Sendable {
        var username: String
        var invite: String?
        var authKey: Data
        var kdf: KDF
        var bundle: Bundle
        var deviceName: String
        var platform = "macos"
    }

    struct PassphraseChange: Encodable, Sendable {
        var authKey: Data
        var newAuthKey: Data
        var kdf: KDF
        var bundle: Bundle
    }

    struct Session: Codable, Equatable, Sendable {
        var device: String
        var token: String
        var expires: String
    }

    struct Device: Codable, Equatable, Identifiable, Sendable {
        var id: String
        var name: String
        var platform: String
        var created: String
        var lastSeen: String
        var current: Bool
    }

    struct Envelope: Codable, Equatable, Sendable {
        var space: String
        var collection: String
        var id: String
        var nonce: Data?
        var ciphertext: Data?
        var deleted: Bool = false
        var cursor: Int64?
        var device: String?
        /// Sent only: store the record only if the server's copy still has this cursor (spec 7.7).
        var ifCursor: Int64?

        init(space: String, collection: String, id: String, nonce: Data?, ciphertext: Data?, deleted: Bool) {
            self.space = space
            self.collection = collection
            self.id = id
            self.nonce = nonce
            self.ciphertext = ciphertext
            self.deleted = deleted
        }

        init(from decoder: any Decoder) throws {
            let values = try decoder.container(keyedBy: CodingKeys.self)
            space = try values.decode(String.self, forKey: .space)
            collection = try values.decode(String.self, forKey: .collection)
            id = try values.decode(String.self, forKey: .id)
            nonce = try values.decodeIfPresent(Data.self, forKey: .nonce)
            ciphertext = try values.decodeIfPresent(Data.self, forKey: .ciphertext)
            deleted = try values.decodeIfPresent(Bool.self, forKey: .deleted) ?? false
            cursor = try values.decodeIfPresent(Int64.self, forKey: .cursor)
            device = try values.decodeIfPresent(String.self, forKey: .device)
        }

        func encode(to encoder: any Encoder) throws {
            // Only what POST /v1/records takes; the server sets the cursor and device.
            var values = encoder.container(keyedBy: CodingKeys.self)
            try values.encode(space, forKey: .space)
            try values.encode(collection, forKey: .collection)
            try values.encode(id, forKey: .id)
            // Deletions too: their nonce and ciphertext are the sealed tombstone (spec 5.1).
            try values.encodeIfPresent(nonce, forKey: .nonce)
            try values.encodeIfPresent(ciphertext, forKey: .ciphertext)
            try values.encode(deleted, forKey: .deleted)
            try values.encodeIfPresent(ifCursor, forKey: .ifCursor)
        }

        private enum CodingKeys: String, CodingKey { case space, collection, id, nonce, ciphertext, deleted, cursor, device, ifCursor }
    }

    struct RecordsPage: Codable, Equatable, Sendable {
        var records: [Envelope]
        var cursor: Int64
        var more: Bool
        var bundleRevision: Int64
        var oldest: Int64
    }
}

// MARK: Errors

enum SyncError: Error, Equatable, LocalizedError {
    case invalidAddress
    case insecureAddress
    case unsupportedServer
    case untrustedCertificate(SyncCertificate)
    case certificateChanged(SyncCertificate)
    case transport(String)
    case badResponse
    /// 401: the token is no longer valid (signed out, removed, or the passphrase changed on another device).
    case signedOut
    case server(status: Int, code: String, message: String, retryAfter: Int?)
    case bundleConflict(SyncAPI.Bundle)
    case wrongPassphrase
    case damagedBundle
    /// The server returned an older key bundle than this device has seen.
    case bundleRollback
    /// The revision inside the key bundle isn't the one the server stored it as (spec 3.2).
    case bundleMismatch
    /// The key bundle has no revision inside: written before Saker checked it (spec 3.2).
    case bundleOutdated
    /// Records were encrypted with an older key bundle than the server's (spec 7.7): read it again and retry.
    case staleBundle
    /// The server sent more than Saker accepts in one sync.
    case tooMuchData
    case cancelled

    static func from(status: Int, data: Data, response: HTTPURLResponse) -> SyncError {
        struct Body: Decodable {
            var error: String?
            var message: String?
            var nonce: Data?
            var ciphertext: Data?
            var revision: Int64?
            var bundleRevision: Int64?
        }
        let body = try? JSONDecoder().decode(Body.self, from: data)
        if status == 401 { return .signedOut }
        if status == 409, let body, let nonce = body.nonce, let ciphertext = body.ciphertext {
            return .bundleConflict(SyncAPI.Bundle(nonce: nonce, ciphertext: ciphertext, revision: body.revision))
        }
        if status == 409, body?.bundleRevision != nil { return .staleBundle }
        let retry = response.value(forHTTPHeaderField: "Retry-After").flatMap { Int($0.trimmingCharacters(in: .whitespaces)) }
            .map { min(max($0, 0), 86_400) }
        return .server(status: status, code: sanitisedCode(body?.error), message: sanitisedMessage(body?.message), retryAfter: retry)
    }

    /// What a server says is shown only in a short, clean form: no control characters or text-direction tricks, at most
    /// 160 characters. It is never logged.
    static func sanitisedMessage(_ text: String?) -> String {
        SyncEngine.cleanText(text, max: 160) ?? ""
    }

    /// An error code is a few lower-case letters and hyphens (spec 7.1), or nothing.
    static func sanitisedCode(_ text: String?) -> String {
        guard let text, (1...32).contains(text.utf8.count), text.utf8.allSatisfy({ (97...122).contains($0) || $0 == 45 }) else { return "" }
        return text
    }

    /// For the log: never anything the server wrote.
    var logDescription: String {
        switch self {
        case .server(let status, let code, _, _): "The server answered \(status)\(code.isEmpty ? "" : " (" + code + ")")"
        default: errorDescription ?? "Unknown error"
        }
    }

    var errorDescription: String? {
        switch self {
        case .invalidAddress: "Enter the server's address, such as https://nas.local:8443."
        case .insecureAddress: "Saker Sync needs an https:// address."
        case .unsupportedServer: "This server doesn't speak Saker Sync version 1."
        case .untrustedCertificate: "macOS doesn't trust this server's certificate. Check its fingerprint before going on."
        case .certificateChanged(let certificate):
            "The server's certificate changed (now \(certificate.grouped)). Saker won't connect until you confirm the new one."
        case .transport(let text): "Couldn't reach the server: \(text)"
        case .badResponse: "The server sent a response Saker doesn't understand."
        case .signedOut: "This Mac was signed out of Saker Sync. Sign in again with your passphrase."
        case .server(let status, _, let message, _):
            switch status {
            case 429: "The server is limiting requests. Saker will try again later."
            case 507: "The server is out of space, so it isn't accepting changes."
            case 413: "The server has no room for more of this account's data."
            case 409: "Another device changed the account at the same time. Saker will try again."
            default:
                (status >= 500 ? "The server had a problem (\(status))." : "The server refused the request (\(status)).")
                    + (message.isEmpty ? "" : " It said: “\(message)”")
            }
        case .bundleConflict: "Another device changed the account's keys at the same time. Try again."
        case .wrongPassphrase: "The passphrase is wrong."
        case .damagedBundle: "The account's keys could not be read."
        case .bundleRollback: "The server sent older account keys than this Mac already has. Saker won't use them; check the server."
        case .bundleMismatch: "The server sent account keys that don't match their revision. Saker won't use them; check the server."
        case .bundleOutdated:
            "The account's keys were written by an earlier test version of Saker Sync, which Saker no longer accepts. Delete the account on the server, then set up sync again."
        case .staleBundle: "The account's keys changed while Saker was sending. It will try again."
        case .tooMuchData: "The server sent more data than Saker accepts in one sync."
        case .cancelled: "Cancelled."
        }
    }
}
