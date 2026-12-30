import Foundation

/// One page visit.
struct HistoryRecord: Codable, Identifiable, Hashable, Sendable {
    var id = UUID()
    var url: String
    var title: String
    var visited: Date
}

/// A bookmark. `folder` is a folder name ("" for none), as on Windows.
struct BookmarkRecord: Codable, Identifiable, Hashable, Sendable {
    var id = UUID()
    var title: String
    var url: String
    var folder: String
}

/// A page saved to read later, as on Windows: read or unread, with where it came from.
struct ReadingListRecord: Codable, Identifiable, Hashable, Sendable {
    var id = UUID()
    var title: String
    var url: String
    var isRead = false
    var added = Date()
    var lastRead: Date?
    /// "This browser", or the import it came from (for example "Safari bookmarks file").
    var source = "This browser"
}

/// The open windows and tabs, saved so they come back when Saker starts.
struct SessionSnapshot: Codable, Equatable, Sendable {
    struct Tab: Codable, Equatable, Sendable {
        var url: String
        var title: String
        /// WebKit's saved back/forward state for the tab, when available.
        var state: Data?
        /// Pinned tabs stay at the start of the strip. Absent in older session files.
        var pinned: Bool?
        /// Muted tabs stay muted after a restart, as on Windows. Absent when not muted.
        var muted: Bool?
        /// The tab's group in `Window.groups`, a pinned tab's colour, and its id in Saker Sync. Absent when there is none.
        var group: UUID?
        var colour: String?
        var shared: UUID?
    }

    struct Window: Codable, Equatable, Sendable {
        var selected: Int
        var tabs: [Tab]
        /// Absent without tab groups, and in older session files.
        var groups: [TabGroup]?
    }

    var windows: [Window] = []
}

/// Browser settings, with the same defaults as Saker for Windows: no search provider until one is chosen,
/// session restore on, and history kept for 90 days.
struct BrowserSettings: Codable, Equatable, Sendable {
    var searchProvider: SearchProvider?
    /// Search engines the user added, and the one chosen (which then replaces `searchProvider`).
    var customSearchEngines: [CustomSearchEngine] = []
    var customSearchEngineID: UUID?
    var restoreSession = true
    /// 0 keeps history until it is cleared.
    var historyRetentionDays = 90
    /// Whether first-launch setup has been completed or skipped.
    var setupDone = false
    /// The setup step to resume at, after "Finish later".
    var setupStep = 0
    /// Load pages only over HTTPS, asking before falling back to HTTP. Off by default.
    var httpsOnly = false
    /// WebKit's Safe Browsing warnings before phishing and malware sites. On by default.
    var warnAboutDangerousSites = true
    /// Global Privacy Control: asks websites not to sell or share personal data. On by default.
    var globalPrivacyControl = true
    /// Background tabs unused for this many minutes are put to sleep; 0 never.
    var sleepTabsAfterMinutes = 60
    /// Lets Safari's Develop menu inspect Saker's pages. Off by default.
    var allowWebInspector = false
    /// Videos and audio with sound wait for a click before playing. On by default; muted autoplay still works.
    var blockAutoplayWithSound = true
    /// The address bar shows the whole address instead of the site's host. Off by default, as in Safari.
    var showFullAddress = false
    /// Extensions the user pinned: they have their own toolbar button. The others are behind the Extensions button.
    var pinnedExtensions: [String] = []
    /// What a new window and a new tab show.
    var newWindowsOpenWith = PageChoice.startPage
    var newTabsOpenWith = PageChoice.startPage
    /// The home page's address; empty for the start page.
    var homePage = ""
    /// The Home button in the toolbar. Off by default, as in Chrome and Edge.
    var showHomeButton = false
    /// The favourites bar under the toolbar. Off by default.
    var showFavouritesBar = false
    /// The Favourites (star), Downloads and Saker Sync buttons in the toolbar. On by default; kept on this Mac only.
    var showFavouritesButton = true
    var showDownloadsButton = true
    var showSyncButton = true
    /// Smallest text size pages may use, in points; 0 for no minimum (Safari's Accessibility setting).
    var minimumFontSize = 0
    /// A save panel for every download instead of saving straight to Downloads. Off by default.
    var askWhereToSave = false
    /// What happens when a website asks, for each kind of permission without a remembered answer: true allows
    /// (pop-ups only), false blocks, missing asks (pop-ups: blocked with a notice).
    var permissionDefaults: [String: Bool] = [:]

    enum PageChoice: String, Codable, CaseIterable, Sendable {
        case startPage, homePage, blankPage
        var title: String {
            switch self {
            case .startPage: "Start page"
            case .homePage: "Home page"
            case .blankPage: "Blank page"
            }
        }
    }

    /// The home page, when it is a website (only http and https).
    var homeURL: URL? { Self.homeURL(from: homePage) }

    static func homeURL(from text: String) -> URL? {
        let text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, case .navigate(let url) = AddressResolver.resolve(text, search: .none),
              ["http", "https"].contains(url.scheme?.lowercased() ?? ""), url.user == nil, url.password == nil else { return nil }
        return url
    }

    init() {}

    init(from decoder: any Decoder) throws {
        // Missing keys keep their defaults, so older settings files still load.
        let values = try decoder.container(keyedBy: CodingKeys.self)
        searchProvider = try values.decodeIfPresent(SearchProvider.self, forKey: .searchProvider)
        // Engines whose address no longer passes the rules are dropped rather than used.
        customSearchEngines = (try values.decodeIfPresent([CustomSearchEngine].self, forKey: .customSearchEngines) ?? [])
            .filter { SearchTemplate.canonical($0.template) == $0.template && !$0.name.isEmpty }
        customSearchEngineID = try values.decodeIfPresent(UUID.self, forKey: .customSearchEngineID)
        restoreSession = try values.decodeIfPresent(Bool.self, forKey: .restoreSession) ?? true
        historyRetentionDays = max(0, try values.decodeIfPresent(Int.self, forKey: .historyRetentionDays) ?? 90)
        setupDone = try values.decodeIfPresent(Bool.self, forKey: .setupDone) ?? false
        setupStep = max(0, try values.decodeIfPresent(Int.self, forKey: .setupStep) ?? 0)
        allowWebInspector = try values.decodeIfPresent(Bool.self, forKey: .allowWebInspector) ?? false
        blockAutoplayWithSound = try values.decodeIfPresent(Bool.self, forKey: .blockAutoplayWithSound) ?? true
        httpsOnly = try values.decodeIfPresent(Bool.self, forKey: .httpsOnly) ?? false
        warnAboutDangerousSites = try values.decodeIfPresent(Bool.self, forKey: .warnAboutDangerousSites) ?? true
        globalPrivacyControl = try values.decodeIfPresent(Bool.self, forKey: .globalPrivacyControl) ?? true
        sleepTabsAfterMinutes = max(0, try values.decodeIfPresent(Int.self, forKey: .sleepTabsAfterMinutes) ?? 60)
        showFullAddress = try values.decodeIfPresent(Bool.self, forKey: .showFullAddress) ?? false
        pinnedExtensions = try values.decodeIfPresent([String].self, forKey: .pinnedExtensions) ?? []
        newWindowsOpenWith = (try? values.decodeIfPresent(PageChoice.self, forKey: .newWindowsOpenWith)) ?? .startPage
        newTabsOpenWith = (try? values.decodeIfPresent(PageChoice.self, forKey: .newTabsOpenWith)) ?? .startPage
        homePage = try values.decodeIfPresent(String.self, forKey: .homePage) ?? ""
        showHomeButton = try values.decodeIfPresent(Bool.self, forKey: .showHomeButton) ?? false
        showFavouritesBar = try values.decodeIfPresent(Bool.self, forKey: .showFavouritesBar) ?? false
        showFavouritesButton = try values.decodeIfPresent(Bool.self, forKey: .showFavouritesButton) ?? true
        showDownloadsButton = try values.decodeIfPresent(Bool.self, forKey: .showDownloadsButton) ?? true
        showSyncButton = try values.decodeIfPresent(Bool.self, forKey: .showSyncButton) ?? true
        askWhereToSave = try values.decodeIfPresent(Bool.self, forKey: .askWhereToSave) ?? false
        minimumFontSize = min(max(0, try values.decodeIfPresent(Int.self, forKey: .minimumFontSize) ?? 0), 24)
        permissionDefaults = (try values.decodeIfPresent([String: Bool].self, forKey: .permissionDefaults) ?? [:])
            // Only pop-ups may be allowed for every site; camera, microphone and notifications always ask or block.
            .filter { $0.key == SitePermissionKind.popups.rawValue || $0.value == false }
    }

    /// Where address-bar searches go.
    var searchTarget: AddressResolver.SearchTarget {
        if let id = customSearchEngineID {
            return customSearchEngines.first { $0.id == id }.map { .template($0.template) } ?? .unavailable
        }
        return searchProvider.map { .template($0.template) } ?? .none
    }

    /// The chosen search engine's name, or nil when searches are off.
    var searchName: String? {
        if let id = customSearchEngineID { return customSearchEngines.first { $0.id == id }?.name ?? "Unavailable custom engine" }
        return searchProvider?.name
    }
}

/// Something a website may ask to use.
enum SitePermissionKind: String, Codable, CaseIterable, Sendable {
    case camera, microphone, popups, notifications

    var name: String {
        switch self {
        case .camera: "camera"
        case .microphone: "microphone"
        case .popups: "pop-ups"
        case .notifications: "notifications"
        }
    }
}

/// A remembered answer: the site (scheme, host and port) may, or may not, use something.
struct SitePermission: Codable, Hashable, Identifiable, Sendable {
    var origin: String
    var kind: SitePermissionKind
    var allowed: Bool
    var id: String { origin + " " + kind.rawValue }

    /// Whether answers may be kept for an origin: only a website has a name of its own. All files on this Mac share one.
    static func isWebsite(_ origin: String) -> Bool {
        ["https://", "http://"].contains { origin.hasPrefix($0) && origin.count > $0.count }
    }

    /// "https://meet.example:8443" style key for a security origin.
    static func origin(scheme: String, host: String, port: Int) -> String {
        let defaultPort = (scheme == "https" && port == 443) || (scheme == "http" && port == 80) || port == 0
        return "\(scheme)://\(host)" + (defaultPort ? "" : ":\(port)")
    }
}

/// A row under the address bar: a bookmark, a page from history, an add-on's suggestion, or what Return does (go to a site,
/// or search).
struct Suggestion: Identifiable, Hashable, Sendable {
    enum Source: Sendable { case bookmark, history, addOn, site, search }
    var id: String { url }
    var title: String
    var url: String
    var source: Source
    /// Shown in place of the address.
    var detail: String?
}

/// Rules shared by history, bookmarks and suggestions. Nothing here leaves the device.
enum BrowsingDataRules {
    /// Only ordinary web pages are recorded or bookmarked: http(s) without credentials in the address.
    static func isRecordable(_ url: URL?) -> Bool {
        guard let url, let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https",
              url.host() != nil, url.user == nil, url.password == nil else { return false }
        return true
    }

    /// Longer addresses are not kept in history, favourites or the Reading List (Saker Sync has the same limit).
    static let addressLimit = 8192
    static let titleLimit = 4096

    static func title(_ text: String) -> String { text.limited(characters: titleLimit, bytes: titleLimit) }
    static func folder(_ text: String) -> String { text.limited(characters: 256, bytes: 1024) }

    /// A web page's address as it is kept, or nil. A very long one loses its #fragment, where pages keep their own data.
    static func storable(_ url: URL) -> String? {
        guard isRecordable(url) else { return nil }
        let text = url.absoluteString
        if text.utf8.count <= addressLimit { return text }
        let short = String(text.prefix { $0 != "#" })
        return short.utf8.count <= addressLimit ? short : nil
    }

    /// Whether a host is this Mac itself: localhost or an address in 127.0.0.0/8, never a name that only looks like one.
    static func isThisMac(_ host: String) -> Bool {
        if ["localhost", "::1", "[::1]"].contains(host) || host.hasSuffix(".localhost") { return true }
        var address = in_addr()
        return inet_pton(AF_INET, host, &address) == 1 && UInt32(bigEndian: address.s_addr) >> 24 == 127
    }

    /// HTTPS-only mode: the https address to try instead of an http one, or nil when it should load as it is
    /// (already secure, not http, or a server on this Mac or the local network's own names).
    static func httpsUpgrade(of url: URL) -> URL? {
        guard url.scheme?.lowercased() == "http", let host = url.host()?.lowercased(), !host.isEmpty else { return nil }
        guard !isThisMac(host), !host.hasSuffix(".local"), var parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return nil }
        parts.scheme = "https"
        if parts.port == 80 { parts.port = nil }
        return parts.url
    }

    /// True if every word of the query appears in the title or the address (ignoring case and accents).
    static func matches(_ query: String, title: String, url: String) -> Bool {
        let words = query.split(whereSeparator: \.isWhitespace)
        if words.isEmpty { return true }
        let haystack = title + " " + url
        return words.allSatisfy { haystack.range(of: $0, options: [.caseInsensitive, .diacriticInsensitive]) != nil }
    }

    /// The address without its scheme and a leading "www.", for matching what people type.
    static func stripped(_ url: String) -> String {
        var text = url.lowercased()
        for prefix in ["https://", "http://"] where text.hasPrefix(prefix) { text.removeFirst(prefix.count) }
        if text.hasPrefix("www.") { text.removeFirst(4) }
        return text
    }

    /// Suggestions for typed text: addresses that start with it first, then bookmarks, then the most visited and
    /// most recent pages. Each address appears once.
    static func suggestions(for input: String, bookmarks: [BookmarkRecord], history: [HistoryRecord],
                            limit: Int = 8) -> [Suggestion] {
        let query = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !query.isEmpty else { return [] }
        let typed = stripped(query)

        struct Candidate {
            var title: String
            var url: String
            var bookmarked = false
            var visits = 0
            var last = Date.distantPast
        }
        var candidates: [String: Candidate] = [:]
        for bookmark in bookmarks where matches(query, title: bookmark.title, url: bookmark.url) {
            candidates[bookmark.url, default: Candidate(title: bookmark.title, url: bookmark.url)].bookmarked = true
        }
        for visit in history where matches(query, title: visit.title, url: visit.url) {
            var candidate = candidates[visit.url] ?? Candidate(title: visit.title, url: visit.url)
            candidate.visits += 1
            if visit.visited > candidate.last {
                candidate.last = visit.visited
                if !candidate.bookmarked, !visit.title.isEmpty { candidate.title = visit.title }
            }
            candidates[visit.url] = candidate
        }
        let ranked = candidates.values.sorted { a, b in
            let aPrefix = stripped(a.url).hasPrefix(typed), bPrefix = stripped(b.url).hasPrefix(typed)
            if aPrefix != bPrefix { return aPrefix }
            if a.bookmarked != b.bookmarked { return a.bookmarked }
            if a.visits != b.visits { return a.visits > b.visits }
            if a.last != b.last { return a.last > b.last }
            return a.url < b.url
        }
        return ranked.prefix(limit).map {
            Suggestion(title: $0.title.isEmpty ? $0.url : $0.title, url: $0.url, source: $0.bookmarked ? .bookmark : .history)
        }
    }
}

extension HistoryRecord {
    /// Roughly what it takes in its file.
    var size: Int { url.utf8.count + title.utf8.count }
}

extension BookmarkRecord {
    var size: Int { url.utf8.count + title.utf8.count + folder.utf8.count }
}
