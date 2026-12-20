import CryptoKit
import Foundation
import Security

/// What the padlock's Connection Details show: the site's certificate (from the page's own connection), and, when the
/// user asks, the TLS version and cipher suite. WebKit doesn't report those for a page, so Saker reads them from one
/// fresh connection to the same site (no cookies or stored data), made only when the user clicks Check Encryption.
struct CertificateSummary: Equatable, Sendable {
    var subject: String
    var issuer: String
    var validFrom: Date?
    var validUntil: Date?
    var key: String
    var fingerprint: String
    var chainLength: Int

    init?(trust: SecTrust) {
        guard let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let leaf = chain.first else { return nil }
        subject = SecCertificateCopySubjectSummary(leaf) as String? ?? "Unknown"
        issuer = chain.count > 1 ? (SecCertificateCopySubjectSummary(chain[1]) as String? ?? "Unknown") : "Itself (self-signed)"
        validFrom = SecCertificateCopyNotValidBeforeDate(leaf) as Date?
        validUntil = SecCertificateCopyNotValidAfterDate(leaf) as Date?
        key = Self.describeKey(SecCertificateCopyKey(leaf))
        fingerprint = SHA256.hash(data: SecCertificateCopyData(leaf) as Data).map { String(format: "%02X", $0) }.joined(separator: ":")
        chainLength = chain.count
    }

    static func describeKey(_ key: SecKey?) -> String {
        guard let key, let attributes = SecKeyCopyAttributes(key) as? [CFString: Any] else { return "Unknown" }
        let bits = attributes[kSecAttrKeySizeInBits] as? Int ?? 0
        let type = attributes[kSecAttrKeyType] as? String
        let name = type == (kSecAttrKeyTypeRSA as String) ? "RSA" : type == (kSecAttrKeyTypeECSECPrimeRandom as String) ? "ECDSA" : "Other"
        return bits > 0 ? "\(name) \(bits)-bit" : name
    }
}

struct EncryptionSummary: Equatable, Sendable {
    var protocolVersion: String
    var cipherSuite: String

    static func name(of version: tls_protocol_version_t) -> String {
        switch version {
        case .TLSv13: "TLS 1.3"
        case .TLSv12: "TLS 1.2"
        case .TLSv11: "TLS 1.1 (outdated)"
        case .TLSv10: "TLS 1.0 (outdated)"
        case .DTLSv12: "DTLS 1.2"
        case .DTLSv10: "DTLS 1.0"
        default: "Unknown (\(version.rawValue))"
        }
    }

    static func name(of suite: tls_ciphersuite_t) -> String {
        switch suite {
        case .AES_128_GCM_SHA256: "TLS_AES_128_GCM_SHA256"
        case .AES_256_GCM_SHA384: "TLS_AES_256_GCM_SHA384"
        case .CHACHA20_POLY1305_SHA256: "TLS_CHACHA20_POLY1305_SHA256"
        case .ECDHE_ECDSA_WITH_AES_128_GCM_SHA256: "ECDHE-ECDSA-AES128-GCM-SHA256"
        case .ECDHE_ECDSA_WITH_AES_256_GCM_SHA384: "ECDHE-ECDSA-AES256-GCM-SHA384"
        case .ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256: "ECDHE-ECDSA-CHACHA20-POLY1305"
        case .ECDHE_RSA_WITH_AES_128_GCM_SHA256: "ECDHE-RSA-AES128-GCM-SHA256"
        case .ECDHE_RSA_WITH_AES_256_GCM_SHA384: "ECDHE-RSA-AES256-GCM-SHA384"
        case .ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256: "ECDHE-RSA-CHACHA20-POLY1305"
        case .ECDHE_ECDSA_WITH_AES_128_CBC_SHA256: "ECDHE-ECDSA-AES128-SHA256 (CBC)"
        case .ECDHE_RSA_WITH_AES_128_CBC_SHA256: "ECDHE-RSA-AES128-SHA256 (CBC)"
        case .RSA_WITH_AES_128_GCM_SHA256: "RSA-AES128-GCM-SHA256 (no forward secrecy)"
        case .RSA_WITH_AES_256_GCM_SHA384: "RSA-AES256-GCM-SHA384 (no forward secrecy)"
        default: String(format: "Cipher suite 0x%04X", suite.rawValue)
        }
    }

    /// Opens one connection to `url`'s site and reports how it was encrypted. A certificate the system rejects is
    /// accepted only if it is exactly `acceptedLeaf` (the certificate the user already chose to trust for the page).
    static func check(_ url: URL, acceptedLeaf: Data?) async throws -> EncryptionSummary {
        guard url.scheme?.lowercased() == "https", let host = url.host() else { throw URLError(.unsupportedURL) }
        var components = URLComponents()
        components.scheme = "https"
        components.host = host
        components.port = url.port
        components.path = "/"
        guard let target = components.url else { throw URLError(.badURL) }
        let probe = Probe(acceptedLeaf: acceptedLeaf)
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieStorage = nil
        configuration.urlCache = nil
        configuration.httpShouldSetCookies = false
        configuration.timeoutIntervalForRequest = 15
        let session = URLSession(configuration: configuration, delegate: probe, delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        var request = URLRequest(url: target)
        request.httpMethod = "HEAD"
        _ = try await session.data(for: request)
        guard let found = probe.result() else { throw URLError(.secureConnectionFailed) }
        return found
    }

    private final class Probe: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
        private let acceptedLeaf: Data?
        private let lock = NSLock()
        private var found: EncryptionSummary?

        init(acceptedLeaf: Data?) { self.acceptedLeaf = acceptedLeaf }

        func result() -> EncryptionSummary? { lock.withLock { found } }

        func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge)
            async -> (URLSession.AuthChallengeDisposition, URLCredential?) {
            guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
                  let trust = challenge.protectionSpace.serverTrust else { return (.performDefaultHandling, nil) }
            if SecTrustEvaluateWithError(trust, nil) { return (.performDefaultHandling, nil) }
            guard let acceptedLeaf, let leaf = (SecTrustCopyCertificateChain(trust) as? [SecCertificate])?.first,
                  SecCertificateCopyData(leaf) as Data == acceptedLeaf else { return (.cancelAuthenticationChallenge, nil) }
            return (.useCredential, URLCredential(trust: trust))
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didFinishCollecting metrics: URLSessionTaskMetrics) {
            guard let transaction = metrics.transactionMetrics.last(where: { $0.negotiatedTLSProtocolVersion != nil }),
                  let version = transaction.negotiatedTLSProtocolVersion, let suite = transaction.negotiatedTLSCipherSuite
            else { return }
            lock.withLock {
                found = EncryptionSummary(protocolVersion: EncryptionSummary.name(of: version),
                                          cipherSuite: EncryptionSummary.name(of: suite))
            }
        }
    }
}
