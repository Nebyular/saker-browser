import Foundation

/// Built-in search providers, with the same fixed HTTPS templates as Saker for Windows.
enum SearchProvider: String, CaseIterable, Codable, Sendable {
    case duckDuckGo, google, bing, brave

    var name: String {
        switch self {
        case .duckDuckGo: "DuckDuckGo"
        case .google: "Google"
        case .bing: "Bing"
        case .brave: "Brave Search"
        }
    }

    var template: String {
        switch self {
        case .duckDuckGo: "https://duckduckgo.com/?q={searchTerms}"
        case .google: "https://www.google.com/search?q={searchTerms}"
        case .bing: "https://www.bing.com/search?q={searchTerms}"
        case .brave: "https://search.brave.com/search?q={searchTerms}"
        }
    }
}

enum AddressResolution: Equatable, Sendable {
    case navigate(URL)
    /// Another app's link (mailto:, facetime: …), opened only after the user confirms.
    case external(URL)
    /// An FTP, FTPS or SFTP server, which Saker shows itself.
    case remote(URL)
    /// Nothing is loaded; the message explains why and the typed text is kept.
    case rejected(String)
}

/// Turns address-bar text into a page to load, following the Windows rules: a full http(s) URL loads as typed,
/// a host (with a dot, `localhost`, an IP or host:port) gets `https://`, other schemes are not sent anywhere,
/// and everything else is a search.
enum AddressResolver {
    static let unsupportedAddress = "This address type is not supported."
    static let localFilesUnavailable = "To open a file on this Mac, use File › Open File… (⌘O)."
    static let invalidSearch = "Search text can be up to 2048 characters, without control characters."
    static let noSearchProvider = "To search, choose a search provider in Settings first."
    static let customSearchUnavailable = "The search engine you chose isn't available. Choose another in Settings."

    /// With no provider (the default until one is chosen, as on Windows) searches are refused, never sent anywhere.
    static func resolve(_ input: String, provider: SearchProvider?) -> AddressResolution {
        resolve(input, search: provider.map { .template($0.template) } ?? .none)
    }

    /// Where searches go: nowhere, a template, or a custom engine that no longer exists.
    enum SearchTarget: Equatable, Sendable {
        case none, template(String), unavailable
    }

    static func resolve(_ input: String, search target: SearchTarget) -> AddressResolution {
        let text = input.trimmingCharacters(in: .whitespacesAndNewlines)
        if text.isEmpty { return .navigate(URL(string: "about:blank")!) }

        if let scheme = scheme(of: text) {
            let explicitSearch = isSearchOperatorQuery(text)
            if !explicitSearch, !isBareHostPort(text) {
                switch scheme {
                case "http", "https":
                    guard let url = URL(string: text), url.host() != nil, url.user == nil, url.password == nil else {
                        return .rejected(unsupportedAddress)
                    }
                    return .navigate(url)
                case "about" where text.lowercased() == "about:blank":
                    return .navigate(URL(string: "about:blank")!)
                case "file":
                    return .rejected(localFilesUnavailable)
                case "ftp", "ftps", "sftp":
                    guard let url = URL(string: text), RemoteAddress(url) != nil else { return .rejected(unsupportedAddress) }
                    return .remote(url)
                default:
                    guard let url = externalAppURL(text) else { return .rejected(unsupportedAddress) }
                    return .external(url)
                }
            }
            if explicitSearch { return search(text, target) }
        }

        let hasWhitespace = text.contains { $0.isWhitespace }
        if !hasWhitespace && (isBareHostPort(text) || text.contains(".")
            || text.lowercased().hasPrefix("localhost") || text.hasPrefix("127.") || text.hasPrefix("[")) {
            guard let url = URL(string: "https://" + text), url.host() != nil, url.user == nil, url.password == nil else { return .rejected(unsupportedAddress) }
            return .navigate(url)
        }
        return search(text, target)
    }

    static func search(_ query: String, _ target: SearchTarget) -> AddressResolution {
        switch target {
        case .none: return .rejected(noSearchProvider)
        case .unavailable: return .rejected(customSearchUnavailable)
        case .template(let template):
            guard let url = SearchTemplate.resolve(template, query: query) else { return .rejected(invalidSearch) }
            return .navigate(url)
        }
    }

    /// Schemes Saker never hands to another app: they run code or reach data inside the browser itself.
    static let internalSchemes: Set<String> = ["javascript", "data", "about", "blob", "file", "view-source",
                                               "webkit", "webkit-extension", "applewebdata",
                                               "x-apple-content-filter"]

    /// A link for another app: a known-safe scheme with no credentials, of reasonable length.
    static func externalAppURL(_ text: String) -> URL? {
        guard text.count <= 8192, let url = URL(string: text), let scheme = url.scheme?.lowercased(),
              !internalSchemes.contains(scheme), scheme != "http", scheme != "https",
              RemoteAddress.Scheme(rawValue: scheme) == nil,
              url.user == nil, url.password == nil else { return nil }
        return url
    }

    /// The URI scheme if the text starts with one (letter, then letters, digits, + - .), lowercased.
    private static func scheme(of text: String) -> String? {
        guard let colon = text.firstIndex(of: ":"), colon != text.startIndex else { return nil }
        let name = text[..<colon]
        guard name.count <= 64, let first = name.first, first.isASCII, first.isLetter,
              name.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "+-.".contains($0)) }) else { return nil }
        return name.lowercased()
    }

    /// Familiar search operators such as `site:example.com`, which are searches, not addresses.
    static func isSearchOperatorQuery(_ text: String) -> Bool {
        guard let colon = text.firstIndex(of: ":"), colon != text.startIndex else { return false }
        if text[text.index(after: colon)...].hasPrefix("//") { return false }
        return ["site", "filetype", "intitle", "inurl", "before", "after"].contains(text[..<colon].lowercased())
    }

    /// `host:port` with an optional path, where host is localhost, a dotted host name or IP, or a bracketed IPv6 address.
    static func isBareHostPort(_ text: String) -> Bool {
        if text.contains(where: { $0.isWhitespace }) { return false }
        let host: Substring
        let rest: Substring
        if text.hasPrefix("[") {
            guard let end = text.firstIndex(of: "]"), text.index(after: end) < text.endIndex,
                  text[text.index(after: end)] == ":" else { return false }
            host = text[text.index(after: text.startIndex)..<end]
            guard host.count >= 2, host.contains(":"), host.allSatisfy({ $0.isHexDigit || $0 == ":" || $0 == "." }) else { return false }
            rest = text[text.index(end, offsetBy: 2)...]
        } else {
            guard let colon = text.firstIndex(of: ":"), colon != text.startIndex else { return false }
            host = text[..<colon]
            if host.lowercased() != "localhost" {
                guard host.contains("."), isHostName(host) else { return false }
            }
            rest = text[text.index(after: colon)...]
        }
        let port = rest.prefix { !"/?#".contains($0) }
        guard !port.isEmpty, port.count <= 5, port.allSatisfy({ $0.isASCII && $0.isNumber }), let value = Int(port) else { return false }
        return value <= 65535
    }

    private static func isHostName(_ host: Substring) -> Bool {
        host.split(separator: ".", omittingEmptySubsequences: false).allSatisfy { label in
            (1...63).contains(label.count) && label.first != "-" && label.last != "-"
                && label.allSatisfy { ($0.isASCII && ($0.isLetter || $0.isNumber)) || $0 == "-" || !$0.isASCII }
        }
    }
}
