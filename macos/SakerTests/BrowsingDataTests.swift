import Foundation
import Testing
@testable import Saker

struct BrowsingDataRulesTests {
    private func visit(_ url: String, _ title: String, daysAgo: Double = 0) -> HistoryRecord {
        HistoryRecord(url: url, title: title, visited: Date(timeIntervalSinceNow: -daysAgo * 86_400))
    }

    @Test func onlyWebPagesAreRecorded() {
        #expect(BrowsingDataRules.isRecordable(URL(string: "https://example.com/a")))
        #expect(BrowsingDataRules.isRecordable(URL(string: "http://127.0.0.1:8765/")))
        #expect(!BrowsingDataRules.isRecordable(URL(string: "about:blank")))
        #expect(!BrowsingDataRules.isRecordable(URL(string: "file:///etc/hosts")))
        #expect(!BrowsingDataRules.isRecordable(URL(string: "https://user:pw@example.com")))
        #expect(!BrowsingDataRules.isRecordable(nil))
    }

    @Test func matchingUsesEveryWord() {
        #expect(BrowsingDataRules.matches("saker web", title: "Saker", url: "https://webkit.org"))
        #expect(BrowsingDataRules.matches("CAFÉ", title: "cafe menu", url: ""))
        #expect(!BrowsingDataRules.matches("saker chrome", title: "Saker", url: "https://webkit.org"))
    }

    @Test func suggestionsPreferAddressPrefixThenBookmarksThenVisits() {
        let bookmarks = [BookmarkRecord(title: "Example docs", url: "https://docs.example.com/", folder: "")]
        let history = [
            visit("https://example.com/", "Example", daysAgo: 3),
            visit("https://example.com/", "Example", daysAgo: 1),
            visit("https://news.site/example", "Example news", daysAgo: 0),
            visit("https://docs.example.com/", "Docs", daysAgo: 5),
        ]
        let result = BrowsingDataRules.suggestions(for: "exam", bookmarks: bookmarks, history: history)
        #expect(result.map(\.url) == ["https://example.com/", "https://docs.example.com/", "https://news.site/example"])
        #expect(result[1].source == .bookmark)
        #expect(result[1].title == "Example docs")
        #expect(BrowsingDataRules.suggestions(for: "  ", bookmarks: bookmarks, history: history).isEmpty)
    }

    @Test func suggestionsAreLimitedAndUnique() {
        let history = (0..<20).map { visit("https://site\($0).test/", "Site \($0)") } + [visit("https://site1.test/", "Site 1")]
        let result = BrowsingDataRules.suggestions(for: "site", bookmarks: [], history: history)
        #expect(result.count == 8)
        #expect(Set(result.map(\.url)).count == 8)
        #expect(result.first?.url == "https://site1.test/")
    }
}

@MainActor
struct ProfileStoreTests {
    private func temporaryDirectory() throws -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    @Test func dataSurvivesReopening() throws {
        let directory = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        let visit = store.addVisit(url: URL(string: "https://example.com/")!, title: "")
        #expect(visit != nil)
        store.updateVisitTitle(visit!, title: "Example")
        #expect(store.addVisit(url: URL(string: "about:blank")!, title: "x") == nil)
        store.saveBookmark(title: " Docs ", url: URL(string: "https://docs.example.com/")!, folder: "Work")
        store.sessionProvider = {
            SessionSnapshot(windows: [.init(selected: 0, tabs: [.init(url: "https://example.com/", title: "Example", state: Data([1, 2]))])])
        }
        store.prepareForQuit()

        let reopened = ProfileStore(directory: directory)
        #expect(reopened.history.map(\.title) == ["Example"])
        #expect(reopened.bookmarks.first?.title == "Docs")
        #expect(reopened.bookmarks.first?.folder == "Work")
        #expect(reopened.folders == ["Work"])
        let windows = reopened.takeRestoredSession()
        #expect(windows.first?.tabs.first?.state == Data([1, 2]))
        #expect(reopened.takeRestoredSession().isEmpty)
    }

    @Test func closingTheLastWindowKeepsItsTabsForNextTime() throws {
        let directory = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        var open = [SessionSnapshot.Window(selected: 0, tabs: [.init(url: "https://a.test/", title: "A", state: nil)])]
        store.sessionProvider = { SessionSnapshot(windows: open) }
        store.sessionDidChange()
        store.flush()
        open = []  // The last window closes, then Saker quits.
        store.sessionDidChange()
        store.flush()
        store.prepareForQuit()
        #expect(ProfileStore(directory: directory).takeRestoredSession().first?.tabs.first?.url == "https://a.test/")
    }

    @Test func olderSessionFilesWithoutPinnedStillLoad() throws {
        let json = #"{"windows":[{"selected":0,"tabs":[{"url":"https://a.test/","title":"A"}]}]}"#
        let session = try JSONDecoder().decode(SessionSnapshot.self, from: Data(json.utf8))
        #expect(session.windows.first?.tabs.first?.pinned == nil)
        let pinned = SessionSnapshot.Tab(url: "https://b.test/", title: "B", state: nil, pinned: true)
        let round = try JSONDecoder().decode(SessionSnapshot.Tab.self, from: JSONEncoder().encode(pinned))
        #expect(round.pinned == true)
        #expect(session.windows.first?.tabs.first?.muted == nil)
        let muted = SessionSnapshot.Tab(url: "https://c.test/", title: "C", state: nil, pinned: nil, muted: true)
        #expect(try JSONDecoder().decode(SessionSnapshot.Tab.self, from: JSONEncoder().encode(muted)).muted == true)
    }

    @Test func damagedFileIsSetAsideNotOverwritten() throws {
        let directory = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        try Data("not json".utf8).write(to: directory.appendingPathComponent("history.json"))
        let store = ProfileStore(directory: directory)
        #expect(store.history.isEmpty)
        let names = try FileManager.default.contentsOfDirectory(atPath: directory.path)
        #expect(names.contains { $0.hasPrefix("history.damaged-") })
        #expect(!names.contains("history.json"))
    }

    @Test func historyQueriesAndDeletion() throws {
        let directory = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        let a = store.addVisit(url: URL(string: "https://a.test/")!, title: "Alpha")!
        _ = store.addVisit(url: URL(string: "https://b.test/")!, title: "Beta")
        #expect(store.queryHistory("").map(\.title) == ["Beta", "Alpha"])
        #expect(store.queryHistory("alp").map(\.title) == ["Alpha"])
        store.deleteVisits([a])
        #expect(store.history.map(\.title) == ["Beta"])
        store.clearHistory()
        #expect(store.history.isEmpty)
    }

    @Test func readingListAddsMarksEditsAndPersists() throws {
        let directory = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        #expect(store.saveReadingListEntry(title: " Article ", url: URL(string: "https://a.test/1")!))
        #expect(!store.saveReadingListEntry(title: "x", url: URL(string: "about:blank")!))
        let entry = try #require(store.readingList.first)
        #expect(entry.title == "Article" && !entry.isRead && entry.source == "This browser")

        store.setReadingListRead([entry.id], read: true)
        #expect(store.readingList[0].isRead && store.readingList[0].lastRead != nil)
        // Saving the same page again keeps one entry and makes it unread.
        #expect(store.saveReadingListEntry(title: "Article again", url: URL(string: "https://a.test/1")!))
        #expect(store.readingList.count == 1 && !store.readingList[0].isRead)

        #expect(store.saveReadingListEntry(title: "Second", url: URL(string: "https://b.test/")!))
        // An edit may not take another entry's address.
        #expect(!store.saveReadingListEntry(id: entry.id, title: "Renamed", url: URL(string: "https://b.test/")!))
        #expect(store.saveReadingListEntry(id: entry.id, title: "Renamed", url: URL(string: "https://a.test/2")!))
        #expect(store.queryReadingList("").map(\.title) == ["Second", "Renamed"])

        let imported = store.importReadingList([.init(title: "Second", url: "https://b.test/", folder: ""),
                                                .init(title: "", url: "https://c.test/", folder: "")], source: "Safari")
        #expect(imported.added == 1 && imported.duplicates == 1)
        store.removeReadingListEntries([entry.id])
        store.flush()

        let reopened = ProfileStore(directory: directory)
        #expect(reopened.readingList.map(\.url) == ["https://b.test/", "https://c.test/"])
        #expect(reopened.readingList.last?.title == "https://c.test/" && reopened.readingList.last?.source == "Safari")
    }
}
