import Foundation

/// The rest of an address, completed in the address bar as the user types, as in other browsers: first the site
/// (`git` gives `github.com`), then, after a slash, one part of the path at a time. Only from this profile's own history and
/// bookmarks; nothing leaves the device.
struct AddressCompletion: Equatable, Sendable {
    /// What the user typed, and what is added after it.
    var typed: String
    var rest: String
    /// Where Return goes.
    var url: String
    var text: String { typed + rest }

    /// A site reached once through a link isn't offered; a bookmark, its front page or a second visit is enough.
    static let visitsNeeded = 2

    static func best(for typed: String, bookmarks: [BookmarkRecord], history: [HistoryRecord], now: Date = Date()) -> AddressCompletion? {
        guard !typed.isEmpty, typed.utf8.count <= 256, !typed.contains(where: \.isWhitespace) else { return nil }
        var wantedScheme: String?, body = Substring(typed)
        for scheme in ["https://", "http://"] where typed.lowercased().hasPrefix(scheme) {
            wantedScheme = scheme
            body = typed.dropFirst(scheme.count)
        }
        guard !body.isEmpty, !"/?#.:@".contains(body.first!) else { return nil }
        // Hosts ignore case; paths don't.
        let hostEnd = body.firstIndex(of: "/")
        let wanted = body[..<(hostEnd ?? body.endIndex)].lowercased() + (hostEnd.map { body[$0...] } ?? "")
        let withWWW = "www.".hasPrefix(wanted) || wanted.hasPrefix("www.")

        struct Candidate { var visits = 0, score = 0.0, url = "" }
        var candidates: [String: Candidate] = [:]
        func add(_ address: String, visits: Int, score: Double) {
            guard let scheme = address.hasPrefix("https://") ? "https://" : address.hasPrefix("http://") ? "http://" : nil,
                  wantedScheme == nil || wantedScheme == scheme else { return }
            var rest = address.utf8.dropFirst(scheme.utf8.count)
            if !withWWW, rest.starts(with: "www.".utf8) { rest = rest.dropFirst(4) }
            guard rest.starts(with: wanted.utf8) else { return }
            let shown = Substring(rest)
            let key: Substring
            if hostEnd == nil {
                key = shown.prefix { !"/?#".contains($0) }
            } else {
                // A page's ? and # parts can hold anything, so such pages aren't completed.
                guard !shown.contains(where: { "?#".contains($0) }) else { return }
                let next = shown.dropFirst(wanted.count).firstIndex(of: "/")
                key = next.map { shown[...$0] } ?? shown
            }
            guard !key.contains("@") else { return }
            var candidate = candidates[String(key)] ?? Candidate()
            // Links mostly lead to deeper pages; the front page is what people type.
            let front = hostEnd == nil && ["", "/"].contains(shown[key.endIndex...])
            candidate.visits += front ? visitsNeeded : visits
            candidate.score += score
            // The address as visited, with its www.; https if the site was ever opened with it.
            if candidate.url.isEmpty || (scheme == "https://" && candidate.url.hasPrefix("http://")) {
                let end = key.endIndex
                candidate.url = scheme + (address.utf8.count - scheme.utf8.count > shown.utf8.count ? "www." : "") + shown[..<end]
                if hostEnd == nil { candidate.url += "/" }
            }
            candidates[String(key)] = candidate
        }
        for bookmark in bookmarks { add(bookmark.url, visits: visitsNeeded, score: 100) }
        for visit in history {
            // Recent visits count for more.
            let days = now.timeIntervalSince(visit.visited) / 86_400
            add(visit.url, visits: 1, score: days < 4 ? 100 : days < 14 ? 70 : days < 31 ? 50 : days < 90 ? 30 : 10)
        }
        // Already the whole address of a known page: Return goes there, never on to a longer one.
        guard candidates[wanted] == nil else { return nil }
        let best = candidates.filter { $0.value.visits >= visitsNeeded }
            .max { ($0.value.score, $1.key.count, $1.key) < ($1.value.score, $0.key.count, $0.key) }
        guard let best else { return nil }
        return AddressCompletion(typed: typed, rest: String(best.key.dropFirst(wanted.count)), url: best.value.url)
    }
}
