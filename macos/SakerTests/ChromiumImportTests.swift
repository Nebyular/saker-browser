import Foundation
import SQLite3
import Testing
@testable import Saker

struct ChromiumImportTests {
    private func temporaryDirectory() throws -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    private func chromeTime(_ date: Date) -> Int64 { Int64((date.timeIntervalSince1970 + ChromiumImport.epochOffset) * 1_000_000) }

    @Test func bookmarksKeepFoldersAndSkipNonWebLinks() throws {
        let json = #"""
        {"roots":{"bookmark_bar":{"type":"folder","name":"Bookmarks bar","children":[
          {"type":"url","name":"WebKit","url":"https://webkit.org/"},
          {"type":"folder","name":"Work","children":[{"type":"url","name":"Docs","url":"https://docs.test/"},
                                                    {"type":"url","name":"Script","url":"javascript:alert(1)"}]}]},
         "other":{"type":"folder","name":"Other bookmarks","children":[{"type":"url","name":"Other","url":"https://other.test/"}]},
         "synced":{"type":"folder","name":"Mobile bookmarks","children":[]}},"version":1}
        """#
        let (entries, skipped) = try ChromiumImport.parseBookmarks(Data(json.utf8))
        #expect(entries == [.init(title: "WebKit", url: "https://webkit.org/", folder: "Bookmarks bar"),
                            .init(title: "Docs", url: "https://docs.test/", folder: "Bookmarks bar / Work"),
                            .init(title: "Other", url: "https://other.test/", folder: "Other bookmarks")])
        #expect(skipped == 1)
        #expect(throws: ChromiumImport.ImportError.damagedBookmarks) { try ChromiumImport.parseBookmarks(Data("[]".utf8)) }
    }

    @Test func historyDatabaseVisitsAreRead() throws {
        let profile = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: profile) }
        var db: OpaquePointer?
        #expect(sqlite3_open(profile.appendingPathComponent("History").path, &db) == SQLITE_OK)
        let now = Date()
        let sql = """
        CREATE TABLE urls(id INTEGER PRIMARY KEY, url LONGVARCHAR, title LONGVARCHAR, visit_count INTEGER, last_visit_time INTEGER);
        CREATE TABLE visits(id INTEGER PRIMARY KEY, url INTEGER, visit_time INTEGER, transition INTEGER);
        INSERT INTO urls VALUES (1, 'https://a.test/', 'A', 2, 0), (2, 'file:///etc/hosts', 'Hosts', 1, 0);
        INSERT INTO visits VALUES (1, 1, \(chromeTime(now.addingTimeInterval(-7200))), 0), (2, 1, \(chromeTime(now.addingTimeInterval(-3600))), 0),
                                  (3, 2, \(chromeTime(now)), 0);
        """
        #expect(sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK)
        sqlite3_close(db)

        let result = try ChromiumImport.read(profile)
        #expect(result.foundHistory)
        #expect(result.visits.map(\.url) == ["https://a.test/", "https://a.test/"])
        #expect(abs(result.visits[1].visited.timeIntervalSince(now.addingTimeInterval(-3600))) < 1)
        #expect(result.skippedVisits == 1 && !result.visitsTrimmed)
        // Choosing the browser's own folder finds its Default profile.
        let browser = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: browser) }
        try FileManager.default.moveItem(at: profile, to: browser.appendingPathComponent("Default"))
        #expect(ChromiumImport.profileFolder(for: browser)?.lastPathComponent == "Default")
        #expect(throws: ChromiumImport.ImportError.notAProfile) { try ChromiumImport.read(FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)) }
    }

    @Test func searchEngineOnlyWhenExactlyBuiltIn() {
        func preferences(_ data: String) -> Data { Data(#"{"default_search_provider_data":{"template_url_data":\#(data)}}"#.utf8) }
        #expect(ChromiumImport.parseSearchPreference(preferences(
            #"{"keyword":"duckduckgo.com","url":"https://duckduckgo.com/?q={searchTerms}","prepopulate_id":92,"short_name":"DuckDuckGo"}"#)).0 == .duckDuckGo)
        #expect(ChromiumImport.parseSearchPreference(preferences(
            #"{"keyword":"google.com","url":"{google:baseURL}search?q={searchTerms}&{google:RLZ}","prepopulate_id":1,"short_name":"Google"}"#)).0 == .google)
        let custom = ChromiumImport.parseSearchPreference(preferences(
            #"{"keyword":"bing.com","url":"https://www.bing.com/search?q={searchTerms}&pc=X","prepopulate_id":3,"short_name":"Bing"}"#))
        #expect(custom.0 == nil && custom.1 != nil)
        let managed = ChromiumImport.parseSearchPreference(preferences(
            #"{"keyword":"bing.com","url":"https://www.bing.com/search?q={searchTerms}","prepopulate_id":3,"enforced_by_policy":true}"#))
        #expect(managed.0 == nil)
        #expect(ChromiumImport.parseSearchPreference(Data("{}".utf8)).0 == nil)
    }
}
