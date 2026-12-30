import AppKit
import Foundation
import Testing
@testable import Saker

struct AddressCompletionTests {
    private let now = Date()
    private func visits(_ url: String, _ count: Int = 2, daysAgo: Double = 1) -> [HistoryRecord] {
        (0..<count).map { _ in HistoryRecord(url: url, title: "", visited: now.addingTimeInterval(-daysAgo * 86_400)) }
    }
    private func best(_ typed: String, _ history: [HistoryRecord], bookmarks: [String] = []) -> AddressCompletion? {
        AddressCompletion.best(for: typed, bookmarks: bookmarks.map { BookmarkRecord(title: "", url: $0, folder: "") }, history: history, now: now)
    }

    @Test func completesTheSiteFirst() {
        let history = visits("https://github.com/Nebyular/saker-browser", 1) + visits("https://github.com/", 1) + visits("https://gitlab.com/")
        #expect(best("gith", history) == AddressCompletion(typed: "gith", rest: "ub.com", url: "https://github.com/"))
        #expect(best("GitH", history)?.text == "GitHub.com")
        // The one used more, and more recently.
        #expect(best("git", history + visits("https://github.com/", 3))?.text == "github.com")
        #expect(best("git", visits("https://github.com/", 3, daysAgo: 200) + visits("https://gitlab.com/", 2))?.text == "gitlab.com")
    }

    @Test func keepsWwwSchemeAndPort() {
        let history = visits("https://www.example.com/page")
        #expect(best("exa", history) == AddressCompletion(typed: "exa", rest: "mple.com", url: "https://www.example.com/"))
        #expect(best("www.ex", history)?.text == "www.example.com")
        #expect(best("https://ex", history)?.text == "https://example.com")
        #expect(best("http://ex", history) == nil)
        #expect(best("rou", visits("http://router:8080/admin"))?.url == "http://router:8080/")
    }

    @Test func afterASlashCompletesOnePartOfThePath() {
        let history = visits("https://github.com/Nebyular/saker-browser") + visits("https://example.com/secret?token=abc")
        #expect(best("github.com/N", history) == AddressCompletion(typed: "github.com/N", rest: "ebyular/", url: "https://github.com/Nebyular/"))
        #expect(best("github.com/Nebyular/s", history)?.text == "github.com/Nebyular/saker-browser")
        #expect(best("github.com/n", history) == nil)
        #expect(best("example.com/s", history) == nil)
    }

    @Test func leavesOtherTextAlone() {
        // One look at the front page is enough; one link to a deeper page isn't.
        #expect(best("exa", visits("https://example.com/", 1))?.text == "example.com")
        #expect(best("exa", visits("https://example.com/story", 1)) == nil)
        #expect(best("exa", [], bookmarks: ["https://example.com/"])?.text == "example.com")
        for typed in ["", "exa mple", "example.com", "/", ".", "?", "https://"] { #expect(best(typed, visits("https://example.com/")) == nil) }
    }

    @Test func aKnownAddressIsNotExtended() {
        let history = visits("https://example.com/page", 1) + visits("https://example.com/page2", 5) + visits("https://example.com.au/", 9)
        #expect(best("example.com/page", history) == nil)
        #expect(best("example.com", history) == nil)
        #expect(best("example.com/pa", history)?.text == "example.com/page2")
    }

    @Test func isQuickWithFullHistory() {
        let history = (0..<50_000).map { HistoryRecord(url: "https://www.site\($0 % 3000).example/page/\($0)", title: "Page \($0)", visited: now) }
        let start = Date()
        #expect(best("site12", history) != nil)
        let took = Date().timeIntervalSince(start)
        print("COMPLETION \(took)")
        #expect(took < 0.5)
    }
}

@MainActor struct AddressRowsTests {
    private let search = AddressResolver.SearchTarget.template(SearchProvider.duckDuckGo.template)

    @Test func theFirstRowSaysWhatReturnDoes() {
        let completion = AddressCompletion(typed: "git", rest: "hub.com", url: "https://github.com/")
        let both = AddressSuggestions.actions(for: "git", completion: completion, search: search, searchName: "DuckDuckGo")
        #expect(both.map(\.source) == [.site, .search])
        #expect(both[0].url == "https://github.com/" && both[1].title == "git")
        #expect(AddressSuggestions.actions(for: "two words", completion: nil, search: search, searchName: "").map(\.source) == [.search])
        #expect(AddressSuggestions.actions(for: "example.com", completion: nil, search: search, searchName: "").map(\.source) == [.site])
        #expect(AddressSuggestions.actions(for: "two words", completion: nil, search: .none, searchName: nil).isEmpty)
    }
}

@MainActor struct TabReturnTests {
    private func page(_ model: BrowserWindowModel, _ host: String) throws -> BrowserTab {
        let tab = BrowserTab(restoring: .init(url: "https://\(host)/", title: host, state: nil), configuration: BrowserTab.makeConfiguration())
        model.insertFromExtension(tab, at: model.tabs.count, select: false)
        return tab
    }

    @Test func backClosesANewTabAndForwardReopensIt() async throws {
        let model = BrowserWindowModel(isPrivate: true)
        let first = try page(model, "first.test"), second = try page(model, "second.test"), other = try page(model, "other.test")
        second.cameFrom = first
        #expect(model.returnTab(of: second) === first && model.returnTab(of: first) == nil && model.returnTab(of: other) == nil)
        second.isPinned = true
        #expect(model.returnTab(of: second) == nil)
        second.isPinned = false

        func closeWithBack(_ tab: BrowserTab) async throws {
            model.select(tab)
            #expect(model.canGoBack)
            model.goBack()
            for _ in 0..<600 where model.tabReturn == nil { try await Task.sleep(for: .milliseconds(50)) }
            #expect(!model.tabs.contains { $0 === tab } && model.selectedTab === first && model.canGoForward)
        }
        try await closeWithBack(second)
        model.goForward()
        let reopened = try #require(model.selectedTab)
        #expect(reopened !== first && reopened.displayAddress == "https://second.test/")
        #expect(model.returnTab(of: reopened) === first && model.tabReturn == nil)

        // Anything else in between, and Forward is the page's own again.
        try await closeWithBack(reopened)
        #expect(!first.webView.allowsBackForwardNavigationGestures)
        model.select(other)
        model.select(first)
        #expect(!model.forwardReopensTab && first.webView.allowsBackForwardNavigationGestures)
    }

    @Test func aNewTabHasNothingToGoBackFrom() {
        let model = BrowserWindowModel(isPrivate: true)
        if model.tabs.isEmpty { model.newTab(opening: .startPage) }
        model.newTab(opening: .startPage)
        #expect(model.selectedTab?.cameFrom === model.tabs.first)
        #expect(!model.canGoBack)
    }

    @Test func onlyAClearSidewaysSwipeCounts() {
        #expect(TabSwipe.direction(across: 120, down: 10) == .back)
        #expect(TabSwipe.direction(across: -120, down: 10) == .forward)
        #expect(TabSwipe.direction(across: 40, down: 0) == nil)
        #expect(TabSwipe.direction(across: 120, down: 100) == nil)
    }
}
