import Foundation

/// addons.mozilla.org (AMO), where Saker finds Firefox extensions, with Windows' rules
/// (ExtensionStoreService.cs): only the official host over HTTPS, only an extension's main listing page, and packages
/// only from AMO's own download paths. The API's SHA-256 is provenance, checked against what is downloaded.
enum AMO {
    static let host = "addons.mozilla.org"
    static let maximumPackageBytes = 32 * 1024 * 1024

    /// No cookies, no stored credentials, and redirects only to AMO package downloads.
    nonisolated static let session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieAcceptPolicy = .never
        configuration.httpShouldSetCookies = false
        configuration.urlCredentialStorage = nil
        configuration.timeoutIntervalForRequest = 30
        configuration.timeoutIntervalForResource = 90
        return URLSession(configuration: configuration, delegate: RedirectPolicy(), delegateQueue: nil)
    }()

    private final class RedirectPolicy: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? {
            request.url.map(AMO.isDownload) == true ? request : nil
        }
    }

    private static func isOfficial(_ url: URL) -> Bool {
        url.scheme == "https" && url.host()?.lowercased() == host && url.port == nil && url.user == nil
            && url.password == nil && url.fragment == nil && url.absoluteString.count <= 8192
    }

    private static func isSlug(_ text: Substring) -> Bool {
        (1...200).contains(text.count) && text.first.map { $0.isASCII && ($0.isLowercase || $0.isNumber) } == true
            && text.allSatisfy { $0.isASCII && ($0.isLowercase || $0.isNumber || $0 == "-" || $0 == "_") }
    }

    private static func isLocale(_ text: Substring) -> Bool {
        (2...24).contains(text.count) && text.allSatisfy { $0.isASCII && ($0.isLetter || $0 == "-") }
    }

    /// The listing's slug for an extension's main page, `https://addons.mozilla.org/[locale/]firefox/addon/<slug>/`;
    /// nil for any other page (versions, reviews), so a different version is never substituted for what was shown.
    static func listingSlug(_ url: URL) -> String? {
        guard isOfficial(url) else { return nil }
        let parts = url.path(percentEncoded: true).split(separator: "/")
        let offset = parts.count == 4 && isLocale(parts[0]) ? 1 : 0
        guard parts.count == offset + 3, parts[offset] == "firefox", parts[offset + 1] == "addon", isSlug(parts[offset + 2]) else { return nil }
        return String(parts[offset + 2])
    }

    /// `https://addons.mozilla.org/firefox/downloads/file/<id>/<name>.xpi`, as the API lists packages.
    static func isPackage(_ url: URL) -> Bool {
        guard isOfficial(url), url.query == nil else { return false }
        let parts = url.path(percentEncoded: true).split(separator: "/", omittingEmptySubsequences: false)
        guard parts.count == 6, parts[0].isEmpty, parts[1] == "firefox", parts[2] == "downloads", parts[3] == "file",
              let id = Int64(parts[4]), id > 0, String(id) == parts[4],
              (5...256).contains(parts[5].count), parts[5].lowercased().hasSuffix(".xpi"), !parts[5].contains("%") else { return false }
        return true
    }

    /// A package address, or AMO's own file storage it redirects to.
    static func isDownload(_ url: URL) -> Bool {
        isPackage(url) || (isOfficial(url) && url.path().hasPrefix("/user-media/addons/") && url.path().lowercased().hasSuffix(".xpi"))
    }
}
