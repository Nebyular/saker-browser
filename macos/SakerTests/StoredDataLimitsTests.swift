import Foundation
import SQLite3
import Testing
@testable import Saker

/// What a website or an import can put into the profile, and what clearing takes out of it.
@MainActor struct StoredDataLimitsTests {
    private func folder() -> URL { FileManager.default.temporaryDirectory.appendingPathComponent("saker-limits-\(UUID().uuidString)", isDirectory: true) }
    private func url(_ text: String) -> URL { URL(string: text)! }

    @Test func historyTakesNoFloods() {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ProfileStore(directory: folder)
        let first = store.addVisit(url: url("https://a.test/"), title: "A")
        #expect(first != nil && store.addVisit(url: url("https://a.test/"), title: "A") == first)
        #expect(store.history.count == 1)
        for number in 0..<300 { store.addVisit(url: url("https://s\(number).flood.test/\(number)"), title: "") }
        #expect(store.history.count == 1 + ProfileStore.siteVisitLimit)
        #expect(store.addVisit(url: url("https://b.example/"), title: "B") != nil)
        // Long addresses: a fragment is dropped, the rest is not cut.
        let long = String(repeating: "x", count: 9000)
        #expect(store.addVisit(url: url("https://c.example/#" + long), title: "") != nil && store.history.last?.url == "https://c.example/")
        #expect(store.addVisit(url: url("https://c.example/" + long), title: "") == nil)
    }

    @Test func anImportNeverPushesOutHistory() {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ProfileStore(directory: folder), now = Date()
        func visits(_ count: Int, _ name: String, age: Double) -> [BrowsingDataImport.Visit] {
            (0..<count).map { .init(url: "https://\(name).test/\($0)", title: "", visited: now.addingTimeInterval(-age - Double($0))) }
        }
        #expect(store.importHistory(visits(ProfileStore.historyLimit - 10, "mine", age: 100_000)).added == ProfileStore.historyLimit - 10)
        #expect(store.importHistory(visits(50, "new", age: 10)).added == 10)
        #expect(store.history.count == ProfileStore.historyLimit && store.history.filter { $0.url.contains("mine") }.count == ProfileStore.historyLimit - 10)
        #expect(store.history.contains { $0.url == "https://new.test/0" })
        #expect(ProfileStore.leftOut(40, limit: 50_000, of: "history visits").count == 1 && ProfileStore.leftOut(0, limit: 1, of: "x").isEmpty)
    }

    @Test func favouritesHaveLimits() {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ProfileStore(directory: folder)
        let long = url("https://a.test/" + String(repeating: "x", count: 9000))
        store.saveBookmark(title: "Long", url: long, folder: "")
        #expect(store.bookmarks.isEmpty)
        #expect(!store.saveReadingListEntry(title: "Long", url: long))
        let entries = (0..<(ProfileStore.bookmarkLimit + 5)).map { BookmarkHTML.Entry(title: "\($0)", url: "https://a.test/\($0)", folder: "") }
        #expect(store.importBookmarks(entries).added == ProfileStore.bookmarkLimit)
        store.saveBookmark(title: "One more", url: url("https://b.test/"), folder: "")
        #expect(store.bookmarks.count == ProfileStore.bookmarkLimit)
        // Changing one still works.
        store.saveBookmark(id: store.bookmarks[0].id, title: "Renamed", url: url("https://a.test/0"), folder: "F")
        #expect(store.bookmarks[0].title == "Renamed" && store.bookmarks[0].folder == "F")
    }

    @Test func accentsDontGetAroundLimits() throws {
        let heavy = "e" + String(repeating: "\u{301}", count: 20_000)
        #expect(BrowsingDataRules.title(heavy).utf8.count <= 4096 && BrowsingDataRules.folder(heavy).utf8.count <= 1024)
        #expect("héllo".limited(characters: 3, bytes: 100) == "hél")
        let html = "<!DOCTYPE NETSCAPE-Bookmark-file-1><DL><p><DT><H3>\(heavy)</H3><DL><p><DT><A HREF=\"https://a.test/\">\(heavy)</A></DL></DL>"
        let entry = try #require(try BookmarkHTML.parse(html).entries.first)
        #expect(entry.title.utf8.count <= 4096 && entry.folder.utf8.count <= 1024)
    }

    @Test func chromiumHistoryStaysSmall() throws {
        let file = folder()
        defer { try? FileManager.default.removeItem(at: file) }
        var db: OpaquePointer?
        #expect(sqlite3_open(file.path, &db) == SQLITE_OK)
        let recent = Int64((Date().timeIntervalSince1970 - 60 + ChromiumImport.epochOffset) * 1_000_000)
        // One page of 8,000 bytes visited 20,000 times, and one address that is too long.
        let sql = """
        CREATE TABLE urls(id INTEGER PRIMARY KEY, url LONGVARCHAR, title LONGVARCHAR);
        CREATE TABLE visits(id INTEGER PRIMARY KEY, url INTEGER, visit_time INTEGER);
        INSERT INTO urls VALUES (1, 'https://a.test/' || hex(zeroblob(4000)), 'A'), (2, 'https://b.test/' || hex(zeroblob(500000)), 'B');
        INSERT INTO visits(url, visit_time) VALUES (2, \(recent));
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000) INSERT INTO visits(url, visit_time) SELECT 1, \(recent) - i FROM n;
        """
        #expect(sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK)
        sqlite3_close(db)
        let result = try ChromiumImport.readHistory(file)
        #expect(result.trimmed && result.skipped == 1)
        #expect(result.visits.reduce(0) { $0 + $1.url.utf8.count } <= ChromiumImport.historyByteLimit + 10_000)
    }

    @Test func aNetworkOfAddressesIsOneSite() {
        #expect(ProfileStore.site(of: url("http://[2001:db8:1:2::1]/")) == ProfileStore.site(of: url("http://[2001:db8:1:2:ffff::9]:8080/")))
        #expect(ProfileStore.site(of: url("http://[2001:db8:1:3::1]/")) != ProfileStore.site(of: url("http://[2001:db8:1:2::1]/")))
        #expect(ProfileStore.site(of: url("https://a.b.test/")) == "b.test")
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ProfileStore(directory: folder)
        for number in 1...200 { store.addVisit(url: url("http://[2001:db8:1:2::\(String(number, radix: 16))]/"), title: "") }
        #expect(store.history.count == ProfileStore.siteVisitLimit)
    }

    @Test func largeItemsAreLimitedByTheirSize() {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ProfileStore(directory: folder), long = String(repeating: "x", count: 8000), now = Date()
        _ = store.importBookmarks((0..<9000).map { .init(title: "\($0)", url: "https://a.test/\($0)/" + long, folder: "") })
        #expect(store.bookmarks.count < 9000 && store.bookmarks.reduce(0) { $0 + $1.size } <= ProfileStore.byteLimit)
        let full = store.bookmarks.count
        store.saveBookmark(title: "B", url: url("https://b.test/" + long), folder: "")
        #expect(store.bookmarks.count == full)

        let kept = store.addVisit(url: url("https://kept.test/"), title: "Kept")
        _ = store.importHistory((1...9000).map { .init(url: "https://a.test/\($0)/" + long, title: "", visited: now.addingTimeInterval(-Double($0))) })
        #expect(store.history.last?.id == kept && store.history.count > 8000 && store.history.count < 9000)
        #expect(store.history.reduce(0) { $0 + $1.size } <= ProfileStore.byteLimit)
        // A new visit still goes in; the oldest make room.
        #expect(store.addVisit(url: url("https://new.test/" + long), title: "") != nil)
        #expect(store.history.reduce(0) { $0 + $1.size } <= ProfileStore.byteLimit)
    }

    @Test func menusShowALimitedNumberOfFavourites() {
        let store = ProfileStore.shared, before = Set(store.bookmarks.map(\.id))
        defer { store.removeBookmarks(Set(store.bookmarks.map(\.id)).subtracting(before)) }
        _ = store.importBookmarks((0..<5000).map { .init(title: "\($0)", url: "https://a.test/\($0)", folder: "F\($0 % 50)") })
        #expect(FavouriteGroups.folders().reduce(0) { $0 + $1.items.count } <= 2000)
    }

    @Test func aHugeRowInAHistoryFileIsNotReadAgainAndAgain() throws {
        let folder = folder()
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appendingPathComponent("History")
        var db: OpaquePointer?
        #expect(sqlite3_open(file.path, &db) == SQLITE_OK)
        let recent = Int64((Date().timeIntervalSince1970 + 11_644_473_600) * 1_000_000) - 60_000_000
        let sql = """
        CREATE TABLE urls(id INTEGER PRIMARY KEY, url LONGVARCHAR, title LONGVARCHAR);
        CREATE TABLE visits(id INTEGER PRIMARY KEY, url INTEGER, visit_time INTEGER);
        INSERT INTO urls VALUES (1, 'https://b.test/' || hex(zeroblob(5000000)), 'B'), (2, 'https://a.test/', 'A');
        INSERT INTO visits(url, visit_time) VALUES (2, \(recent - 100000));
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000) INSERT INTO visits(url, visit_time) SELECT 1, \(recent) - i FROM n;
        """
        #expect(sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK)
        sqlite3_close(db)
        let clock = ContinuousClock(), start = clock.now
        let result = try ChromiumImport.readHistory(file)
        #expect(result.visits.map(\.url) == ["https://a.test/"] && result.skipped == 50_000)
        #expect(clock.now - start < .seconds(10))
    }

    @Test func clearedHistoryIsGoneEverywhere() throws {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        // Unreadable files are set aside as copies.
        for kind in ["history", "bookmarks"] { try Data("{".utf8).write(to: folder.appendingPathComponent(kind + ".json")) }
        try Data("{".utf8).write(to: folder.appendingPathComponent("session.damaged-\(Int(Date().timeIntervalSince1970)).json"))
        try JSONEncoder().encode(SessionSnapshot(windows: [.init(selected: 0, tabs: [.init(url: "https://a.test/", title: "A")])])).write(to: folder.appendingPathComponent("session.json"))
        let store = ProfileStore(directory: folder)
        func aside() throws -> [String] { try FileManager.default.contentsOfDirectory(atPath: folder.path).filter { $0.contains(".damaged-") }.map { $0.components(separatedBy: ".")[0] }.sorted() }
        #expect(try aside() == ["bookmarks", "history", "session"])
        #expect(store.savedSession.windows.count == 1)
        store.clearHistory()
        #expect(store.savedSession.windows.isEmpty)
        #expect(try aside() == ["bookmarks"])
    }

    @Test func onlyWebsitesKeepPermissions() {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ProfileStore(directory: folder)
        for origin in ["file://", "", "https://", "data:"] {
            store.remember(.camera, for: origin, allowed: true)
        }
        #expect(store.permissions.isEmpty)
        store.remember(.camera, for: "https://a.test", allowed: true)
        #expect(store.permission(.camera, for: "https://a.test") == true)
    }

    @Test func onlyThisMacIsExemptFromHTTPS() {
        #expect(BrowsingDataRules.httpsUpgrade(of: url("http://127.evil.example/")) != nil)
        #expect(BrowsingDataRules.httpsUpgrade(of: url("http://127.0.0.1.evil.example/")) != nil)
        #expect(BrowsingDataRules.httpsUpgrade(of: url("http://127.9.8.7/")) == nil)
        #expect(BrowsingDataRules.isThisMac("localhost") && !BrowsingDataRules.isThisMac("128.0.0.1"))
    }

    @Test func nothingIsWrittenAfterQuitting() throws {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = ProfileStore(directory: folder)
        store.saveBookmark(title: "A", url: url("https://a.test/"), folder: "")
        store.prepareForQuit()
        store.saveBookmark(title: "B", url: url("https://b.test/"), folder: "")
        store.flush()
        #expect(ProfileStore(directory: folder).bookmarks.map(\.title) == ["A"])
    }

    @Test func aProfileOpensOnce() throws {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let held = try #require(ProfileLock.take(folder))
        #expect(held >= 0 && ProfileLock.take(folder) == nil)
        close(held)
        let again = try #require(ProfileLock.take(folder))
        #expect(again >= 0)
        close(again)
    }
}
