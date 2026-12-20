import CryptoKit
import Foundation
import Security
import SwiftUI
import WebKit

/// Why a page could not be shown: a short title and reason for the error page, the technical detail behind
/// Show Details, and for certificate problems the certificate itself (so the user may choose to trust it).
struct PageFailure: Equatable {
    enum Kind: Equatable {
        case offline, hostNotFound, cannotConnect, redirects, certificate, secureConnection, insecureFallback,
             rendererEnded, unsupported, other
    }

    var kind: Kind
    var title: String
    var message: String
    var action: String
    /// The address to load again: the page that failed, or the page that was showing when it crashed.
    var url: URL?
    /// HTTPS-only mode found no secure version; the action loads the http page and remembers the choice
    /// for this site until Saker quits.
    var continuesInsecurely = false
    /// The error behind it, for Show Details.
    var detail = ""
    /// A certificate problem the user may choose to accept (never for revoked certificates).
    var certificate: CertificateProblem?

    init(kind: Kind = .other, title: String, message: String, action: String, url: URL?,
         continuesInsecurely: Bool = false, detail: String = "", certificate: CertificateProblem? = nil) {
        self.kind = kind
        self.title = title
        self.message = message
        self.action = action
        self.url = url
        self.continuesInsecurely = continuesInsecurely
        self.detail = detail
        self.certificate = certificate
    }

    /// The error page for a page that arrived with a certificate the system doesn't trust and no exception for it
    /// (WebKit can reuse a connection the user once accepted, so Saker checks each committed page itself).
    static func certificate(_ trust: SecTrust, url: URL) -> PageFailure {
        let problem = CertificateProblem(trust: trust, url: url, code: NSURLErrorServerCertificateUntrusted)
        var failure = PageFailure(kind: .certificate, title: "This connection isn't private",
                                  message: problem?.reason ?? "\(url.host() ?? "The site")'s certificate isn't trusted.",
                                  action: "Go Back", url: url, detail: problem?.detail ?? "")
        failure.certificate = problem?.revoked == true ? nil : problem
        return failure
    }

    /// Whether the system trusts a certificate chain as it is.
    static func isTrusted(_ trust: SecTrust) -> Bool {
        var error: CFError?
        return SecTrustEvaluateWithError(trust, &error)
    }

    /// The error page for a failed load.
    static func from(_ error: NSError) -> PageFailure {
        let failing = error.userInfo[NSURLErrorFailingURLErrorKey] as? URL
        let host = failing?.host() ?? "the site"
        let detail = "\(error.localizedDescription) (\(error.domain) \(error.code))"
        func make(_ kind: Kind, _ title: String, _ message: String, _ action: String = "Try Again") -> PageFailure {
            PageFailure(kind: kind, title: title, message: message, action: action, url: failing, detail: detail)
        }
        guard error.domain == NSURLErrorDomain else {
            if error.domain == "WebKitErrorDomain", error.code == 101 {
                return make(.unsupported, "Can't open this page", "Saker doesn't open this kind of address.", "")
            }
            return make(.other, "Can't open this page", error.localizedDescription)
        }
        switch error.code {
        case NSURLErrorNotConnectedToInternet, NSURLErrorDataNotAllowed, NSURLErrorInternationalRoamingOff:
            return make(.offline, "You're not connected to the internet", "This Mac isn't connected to a network.")
        case NSURLErrorCannotFindHost, NSURLErrorDNSLookupFailed:
            return make(.hostNotFound, "Saker can't find the server",
                        "The name \(host) doesn't exist or couldn't be looked up.")
        case NSURLErrorCannotConnectToHost:
            return make(.cannotConnect, "Can't connect to \(host)", "The server refused the connection.")
        case NSURLErrorTimedOut:
            return make(.cannotConnect, "Can't connect to \(host)", "The server took too long to answer.")
        case NSURLErrorNetworkConnectionLost:
            return make(.cannotConnect, "Can't connect to \(host)", "The connection was lost.")
        case NSURLErrorHTTPTooManyRedirects:
            return make(.redirects, "This page isn't redirecting properly", "\(host) redirected too many times.")
        case NSURLErrorServerCertificateUntrusted, NSURLErrorServerCertificateHasBadDate,
             NSURLErrorServerCertificateHasUnknownRoot, NSURLErrorServerCertificateNotYetValid:
            let trust = error.userInfo[NSURLErrorFailingURLPeerTrustErrorKey].map { $0 as! SecTrust }
            let problem = failing.flatMap { url in trust.flatMap { CertificateProblem(trust: $0, url: url, code: error.code) } }
            var failure = make(.certificate, "This connection isn't private",
                               problem?.reason ?? "\(host)'s certificate isn't trusted.", "Go Back")
            failure.certificate = problem?.revoked == true ? nil : problem
            if let problem { failure.detail += "\n" + problem.detail }
            return failure
        case NSURLErrorSecureConnectionFailed, NSURLErrorClientCertificateRejected, NSURLErrorClientCertificateRequired:
            return make(.secureConnection, "Can't make a secure connection",
                        "\(host) uses an old or unsupported security protocol, or asked for a certificate from this Mac.")
        case NSURLErrorUnsupportedURL, NSURLErrorFileDoesNotExist, NSURLErrorNoPermissionsToReadFile:
            return make(.unsupported, "Can't open this page", error.localizedDescription, "")
        default:
            return make(.other, "Can't open this page", error.localizedDescription)
        }
    }
}

/// A certificate the system didn't trust: what is wrong with it, in plain words, and which certificate it is.
struct CertificateProblem: Equatable {
    let host: String
    /// SHA-256 of the site's own (leaf) certificate.
    let fingerprint: Data
    let reason: String
    let detail: String
    let revoked: Bool

    init?(trust: SecTrust, url: URL, code: Int) {
        guard let host = url.host()?.lowercased(), let leaf = (SecTrustCopyCertificateChain(trust) as? [SecCertificate])?.first
        else { return nil }
        self.host = host
        fingerprint = CertificateProblem.sha256(SecCertificateCopyData(leaf) as Data)
        let chainLength = (SecTrustCopyCertificateChain(trust) as? [SecCertificate])?.count ?? 1
        // Evaluate again for this host to learn the reason.
        var cfError: CFError?
        let copy = CertificateProblem.trust(for: leaf, chain: trust, host: host)
        _ = copy.map { SecTrustEvaluateWithError($0, &cfError) }
        let status = cfError.map { OSStatus(CFErrorGetCode($0)) } ?? errSecNotTrusted
        var revoked = false
        let shortName = host
        switch status {
        case errSecCertificateExpired:
            reason = "The certificate for \(shortName) has expired."
        case errSecCertificateNotValidYet:
            reason = "The certificate for \(shortName) isn't valid yet. Check this Mac's date and time."
        case errSecHostNameMismatch:
            reason = "The certificate was issued for a different website, not \(shortName)."
        case errSecCertificateRevoked:
            reason = "The certificate for \(shortName) has been revoked by its issuer."
            revoked = true
        default:
            switch code {
            case NSURLErrorServerCertificateHasBadDate: reason = "The certificate for \(shortName) has expired."
            case NSURLErrorServerCertificateNotYetValid: reason = "The certificate for \(shortName) isn't valid yet."
            default:
                reason = chainLength <= 1
                    ? "\(shortName) uses a self-signed certificate, which no authority vouches for."
                    : "The certificate for \(shortName) is from an issuer this Mac doesn't trust."
            }
        }
        self.revoked = revoked
        let summary = SecCertificateCopySubjectSummary(leaf) as String? ?? "unknown"
        detail = "Certificate: \(summary)\nSHA-256: \(fingerprint.map { String(format: "%02X", $0) }.joined(separator: ":"))"
            + (cfError.map { "\n\(CFErrorCopyDescription($0) as String)" } ?? "")
    }

    private static func trust(for leaf: SecCertificate, chain: SecTrust, host: String) -> SecTrust? {
        let certificates = (SecTrustCopyCertificateChain(chain) as? [SecCertificate]) ?? [leaf]
        var trust: SecTrust?
        guard SecTrustCreateWithCertificates(certificates as CFArray, SecPolicyCreateSSL(true, host as CFString), &trust) == errSecSuccess
        else { return nil }
        return trust
    }

    static func sha256(_ data: Data) -> Data { Data(SHA256.hash(data: data)) }
}

/// Certificates the user chose to trust from the error page: per site and exact certificate, until Saker quits, and
/// separately for each website data store (each profile and each private window).
@MainActor
enum CertificateExceptions {
    private struct Key: Hashable {
        let store: ObjectIdentifier
        let host: String
    }
    private static var trusted: [Key: Set<Data>] = [:]

    static func add(_ problem: CertificateProblem, in store: WKWebsiteDataStore) {
        guard !problem.revoked else { return }
        trusted[Key(store: ObjectIdentifier(store), host: problem.host), default: []].insert(problem.fingerprint)
    }

    static func remove(host: String, in store: WKWebsiteDataStore) {
        trusted[Key(store: ObjectIdentifier(store), host: host.lowercased())] = nil
    }

    static func hasException(for host: String, in store: WKWebsiteDataStore) -> Bool {
        trusted[Key(store: ObjectIdentifier(store), host: host.lowercased())]?.isEmpty == false
    }

    /// Whether to accept a certificate the system rejects: only the exact certificate the user trusted for this
    /// host, and never a revoked one.
    static func allows(_ trust: SecTrust, host: String, in store: WKWebsiteDataStore) -> Bool {
        guard let fingerprints = trusted[Key(store: ObjectIdentifier(store), host: host.lowercased())],
              let leaf = (SecTrustCopyCertificateChain(trust) as? [SecCertificate])?.first,
              fingerprints.contains(CertificateProblem.sha256(SecCertificateCopyData(leaf) as Data)) else { return false }
        var error: CFError?
        if SecTrustEvaluateWithError(trust, &error) { return false }  // Trusted anyway: the system's handling.
        return error.map { OSStatus(CFErrorGetCode($0)) } != errSecCertificateRevoked
    }
}
