import Foundation
import SQLite3

/// Reads a Chrome or Edge profile folder the user chose, with Windows' rules: bookmarks from `Bookmarks`, individual
/// visits from a private copy of the `History` database, and the stored default search engine from `Preferences`,
/// accepted only when it is exactly one of Saker's built-in providers. Nothing in the profile is changed.
enum ChromiumImport {
    struct Result: Sendable {
        var bookmarks: [BookmarkHTML.Entry] = []
        var skippedBookmarks = 0
        var visits: [BrowsingDataImport.Visit] = []
        var skippedVisits = 0
        /// More visits than the limit were found; the most recent were kept.
        var visitsTrimmed = false
        var searchProvider: SearchProvider?
        /// Why no search engine was taken, when the profile stores one that is not a built-in provider.
        var searchNote: String?
        var foundHistory = false
        var foundBookmarks = false
    }

    enum ImportError: Error, Equatable {
        case notAProfile, unsupportedHistory, damagedBookmarks
    }

    /// Seconds between 1601-01-01 (Chromium's epoch) and 1970-01-01.
    static let epochOffset: Double = 11_644_473_600
    static let visitLimit = 200_000

    /// The chosen folder, or its "Default" profile when the browser's own folder was chosen.
    static func profileFolder(for chosen: URL) -> URL? {
        let manager = FileManager.default
        func isProfile(_ url: URL) -> Bool {
            ["History", "Bookmarks", "Preferences"].contains { manager.fileExists(atPath: url.appendingPathComponent($0).path) }
        }
        if isProfile(chosen) { return chosen }
        let fallback = chosen.appendingPathComponent("Default", isDirectory: true)
        return isProfile(fallback) ? fallback : nil
    }

    static func read(_ chosen: URL) throws -> Result {
        guard let folder = profileFolder(for: chosen) else { throw ImportError.notAProfile }
        var result = Result()
        let bookmarksFile = folder.appendingPathComponent("Bookmarks")
        if let data = try? Data(contentsOf: bookmarksFile), data.count <= BrowsingDataImport.textLimit {
            (result.bookmarks, result.skippedBookmarks) = try parseBookmarks(data)
            result.foundBookmarks = true
        }
        let historyFile = folder.appendingPathComponent("History")
        if FileManager.default.fileExists(atPath: historyFile.path) {
            (result.visits, result.skippedVisits, result.visitsTrimmed) = try readHistory(historyFile)
            result.foundHistory = true
        }
        if let data = try? Data(contentsOf: folder.appendingPathComponent("Preferences")), data.count <= BrowsingDataImport.textLimit {
            (result.searchProvider, result.searchNote) = parseSearchPreference(data)
        }
        return result
    }

    // MARK: Bookmarks

    /// Chrome's `Bookmarks` JSON: the bar, other and mobile roots, with folders joined by " / " as on Windows.
    static func parseBookmarks(_ data: Data) throws -> (entries: [BookmarkHTML.Entry], skipped: Int) {
        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let roots = root["roots"] as? [String: Any] else { throw ImportError.damagedBookmarks }
        var entries: [BookmarkHTML.Entry] = []
        var skipped = 0
        var folders = Set<String>()
        func walk(_ node: [String: Any], path: String, depth: Int) throws {
            guard depth < BookmarkHTML.depthLimit else { throw BookmarkHTML.ImportError.nestedTooDeeply }
            let name = ((node["name"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            switch node["type"] as? String {
            case "url":
                guard let address = node["url"] as? String, let url = URL(string: address), BrowsingDataRules.isRecordable(url) else {
                    skipped += 1
                    return
                }
                guard entries.count < BookmarkHTML.bookmarkLimit else { throw BookmarkHTML.ImportError.tooManyBookmarks }
                entries.append(.init(title: String(name.prefix(4096)), url: url.absoluteString, folder: path))
            case "folder":
                let folder = name.isEmpty ? path : String((path.isEmpty ? name : path + " / " + name).prefix(256))
                if !folder.isEmpty {
                    folders.insert(folder)
                    guard folders.count <= BookmarkHTML.folderLimit else { throw BookmarkHTML.ImportError.tooManyFolders }
                }
                for case let child as [String: Any] in (node["children"] as? [Any]) ?? [] {
                    try walk(child, path: folder, depth: depth + 1)
                }
            default:
                skipped += 1
            }
        }
        for key in ["bookmark_bar", "other", "synced"] {
            if let node = roots[key] as? [String: Any] { try walk(node, path: "", depth: 0) }
        }
        return (entries, skipped)
    }

    // MARK: History

    /// Copies the database first, so a running browser's lock or later writes do not matter, then reads every visit.
    static func readHistory(_ file: URL) throws -> (visits: [BrowsingDataImport.Visit], skipped: Int, trimmed: Bool) {
        let copy = FileManager.default.temporaryDirectory.appendingPathComponent("saker-import-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: copy, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: copy) }
        let database = copy.appendingPathComponent("History")
        try FileManager.default.copyItem(at: file, to: database)
        let journal = file.deletingLastPathComponent().appendingPathComponent("History-journal")
        if FileManager.default.fileExists(atPath: journal.path) {
            try? FileManager.default.copyItem(at: journal, to: copy.appendingPathComponent("History-journal"))
        }

        var handle: OpaquePointer?
        guard sqlite3_open_v2(database.path, &handle, SQLITE_OPEN_READONLY, nil) == SQLITE_OK, let db = handle else {
            sqlite3_close(handle)
            throw ImportError.unsupportedHistory
        }
        defer { sqlite3_close(db) }

        // The expected tables and columns, or nothing is read.
        func columns(_ table: String) -> Set<String> {
            var statement: OpaquePointer?
            defer { sqlite3_finalize(statement) }
            guard sqlite3_prepare_v2(db, "PRAGMA table_info(\(table))", -1, &statement, nil) == SQLITE_OK else { return [] }
            var names = Set<String>()
            while sqlite3_step(statement) == SQLITE_ROW {
                if let text = sqlite3_column_text(statement, 1) { names.insert(String(cString: text)) }
            }
            return names
        }
        guard columns("urls").isSuperset(of: ["id", "url", "title"]), columns("visits").isSuperset(of: ["url", "visit_time"]) else {
            throw ImportError.unsupportedHistory
        }

        var statement: OpaquePointer?
        defer { sqlite3_finalize(statement) }
        let query = "SELECT u.url, u.title, v.visit_time FROM visits AS v JOIN urls AS u ON u.id = v.url ORDER BY v.visit_time DESC LIMIT \(visitLimit + 1)"
        guard sqlite3_prepare_v2(db, query, -1, &statement, nil) == SQLITE_OK else { throw ImportError.unsupportedHistory }
        var visits: [BrowsingDataImport.Visit] = []
        var skipped = 0
        var trimmed = false
        let latest = Date().addingTimeInterval(86_400)
        while sqlite3_step(statement) == SQLITE_ROW {
            guard visits.count + skipped < visitLimit else { trimmed = true; break }
            let address = sqlite3_column_text(statement, 0).map { String(cString: $0) } ?? ""
            let title = sqlite3_column_text(statement, 1).map { String(cString: $0) } ?? ""
            let microseconds = sqlite3_column_int64(statement, 2)
            guard let url = URL(string: address), BrowsingDataRules.isRecordable(url), microseconds > 0 else { skipped += 1; continue }
            let visited = Date(timeIntervalSince1970: Double(microseconds) / 1_000_000 - epochOffset)
            guard visited <= latest, visited.timeIntervalSince1970 > 0 else { skipped += 1; continue }
            visits.append(.init(url: url.absoluteString, title: String(title.prefix(4096)), visited: visited))
        }
        return (visits.reversed(), skipped, trimmed)
    }

    // MARK: Search engine

    /// The stored default in `Preferences`, only when it is exactly a built-in provider (Windows' rule).
    static func parseSearchPreference(_ data: Data) -> (SearchProvider?, String?) {
        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let parent = root["default_search_provider_data"] as? [String: Any],
              let template = parent["template_url_data"] as? [String: Any] else {
            return (nil, nil)  // The browser's own default is in use; there is no stored choice to import.
        }
        guard let keyword = template["keyword"] as? String, let url = template["url"] as? String,
              let id = (template["prepopulate_id"] as? NSNumber)?.intValue else {
            return (nil, "The stored search engine is incomplete.")
        }
        let policy = ["disabled_by_policy", "enforced_by_policy", "featured_by_policy", "created_from_play_api"]
            .contains { (template[$0] as? NSNumber)?.boolValue == true }
            || ((template["policy_origin"] as? NSNumber)?.intValue ?? 0) != 0
        if policy { return (nil, "The stored search engine is managed by policy.") }
        switch (id, keyword) {
        case (1, "google.com") where url.hasPrefix("{google:baseURL}search?q={searchTerms}"): return (.google, nil)
        case (3, "bing.com") where url == "https://www.bing.com/search?q={searchTerms}": return (.bing, nil)
        case (92, "duckduckgo.com") where url == "https://duckduckgo.com/?q={searchTerms}": return (.duckDuckGo, nil)
        case (109, "search.brave.com") where url == "https://search.brave.com/search?q={searchTerms}": return (.brave, nil)
        default: return (nil, "The stored search engine is custom or changed, so it was not imported.")
        }
    }
}
