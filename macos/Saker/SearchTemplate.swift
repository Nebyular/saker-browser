import Foundation

/// A search engine the user added, by name and search address.
struct CustomSearchEngine: Codable, Equatable, Identifiable, Sendable {
    var id = UUID()
    var name: String
    /// A canonical template from `SearchTemplate.canonical`.
    var template: String

    var host: String { URL(string: template.replacingOccurrences(of: SearchTemplate.slot, with: "q"))?.host() ?? "" }
}

/// Custom search addresses, with Windows' rules (SearchTemplate.cs, "https-query-slot-v1"): an HTTPS address with no
/// credentials or fragment, where `{searchTerms}` is one whole query value, sent as UTF-8 GET, with no other
/// placeholders. Searches can then only ever go to the host the user typed.
enum SearchTemplate {
    static let slot = "{searchTerms}"
    static let invalid = "Use an HTTPS address with {searchTerms} as one whole query value, such as https://example.com/search?q={searchTerms}. Other placeholders and sign-in details are not supported."

    private static func isUnreserved(_ c: Character) -> Bool {
        c.isASCII && (c.isLetter || c.isNumber || "-._~".contains(c))
    }

    /// The template in canonical form (lowercased host, default port dropped), or nil if Windows would refuse it.
    static func canonical(_ input: String) -> String? {
        let template = input.trimmingCharacters(in: .whitespaces)
        guard !template.isEmpty, template.count <= 8192, template.lowercased().hasPrefix("https://") else { return nil }
        let parts = template.components(separatedBy: slot)
        guard parts.count == 2 else { return nil }
        let literal = Array(parts.joined())
        var i = 0
        while i < literal.count {
            let c = literal[i]
            guard let ascii = c.asciiValue, (33...126).contains(ascii), isUnreserved(c) || ":/?[]@!$&'()*+,;=%".contains(c) else { return nil }
            if c == "%" {
                guard i + 2 < literal.count, literal[i + 1].isHexDigit, literal[i + 2].isHexDigit,
                      let byte = UInt8(String(literal[(i + 1)...(i + 2)]), radix: 16),
                      byte >= 32, byte != 127, byte != 123, byte != 125 else { return nil }
                i += 2
            }
            i += 1
        }
        if String(literal).lowercased().contains("%s") { return nil }
        guard let query = template.firstIndex(of: "?"), template.distance(from: template.startIndex, to: query) >= 8,
              let slotRange = template.range(of: slot), slotRange.lowerBound > query else { return nil }
        let beforeQuery = template[..<query]
        let afterScheme = beforeQuery.index(beforeQuery.startIndex, offsetBy: 8)
        let slash = beforeQuery[afterScheme...].firstIndex(of: "/")
        let authority = beforeQuery[afterScheme..<(slash ?? beforeQuery.endIndex)]
        guard !authority.isEmpty, !authority.contains("%"), !authority.contains("@") else { return nil }
        let path = slash.map { String(beforeQuery[$0...]) } ?? "/"
        for segment in path.split(separator: "/", omittingEmptySubsequences: false) {
            let dots = segment.replacingOccurrences(of: "%2e", with: ".", options: .caseInsensitive)
            if dots == "." || dots == ".." { return nil }
        }
        let pairs = template[template.index(after: query)...].split(separator: "&", omittingEmptySubsequences: false)
        guard pairs.count <= 16 else { return nil }
        var keys = Set<Substring>(), slots = 0
        for pair in pairs {
            guard let eq = pair.firstIndex(of: "=") else { return nil }
            let key = pair[..<eq], value = pair[pair.index(after: eq)...]
            guard (1...64).contains(key.count), key.allSatisfy(isUnreserved), keys.insert(key).inserted else { return nil }
            if value.contains(slot) {
                guard value == slot else { return nil }
                slots += 1
            }
        }
        guard slots == 1, let url = URL(string: template.replacingOccurrences(of: slot, with: "query")),
              url.scheme?.lowercased() == "https", url.user == nil, url.password == nil, url.fragment == nil,
              let host = url.host(), !host.isEmpty, !host.hasSuffix(".") else { return nil }
        let port = url.port.map { $0 == 443 ? "" : ":\($0)" } ?? ""
        let hostText = host.contains(":") ? "[\(host.lowercased())]" : host.lowercased()
        return "https://" + hostText + port + path + "?" + template[template.index(after: query)...]
    }

    /// The search address for a query, or nil if the template or query is not allowed.
    static func resolve(_ template: String, query: String) -> URL? {
        guard let canonical = canonical(template), (1...2048).contains(query.count),
              !query.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }),
              let encoded = query.addingPercentEncoding(withAllowedCharacters: unreserved),
              let expected = URL(string: canonical.replacingOccurrences(of: slot, with: "query")) else { return nil }
        let text = canonical.replacingOccurrences(of: slot, with: encoded)
        guard text.count <= 32768, let url = URL(string: text), url.scheme == "https", url.user == nil, url.fragment == nil,
              url.host() == expected.host(), url.port == expected.port else { return nil }
        return url
    }

    /// RFC 3986 unreserved characters, matching .NET's Uri.EscapeDataString.
    static let unreserved = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
}
