import AppKit
import Testing
import WebKit
@testable import Saker

@MainActor
struct PageLeavingTests {
    @Test func closingATabAsksThePageAndClosesOnlyThatTab() async throws {
        #expect(PageLeaving.canAskBeforeClosing)
        let model = BrowserWindowModel(isPrivate: true)
        model.newTab()
        model.newTab()
        let count = model.tabs.count
        let tab = try #require(model.selectedTab)
        tab.webView.loadHTMLString("<p>Nothing unsaved</p>", baseURL: URL(string: "https://example.com/"))
        for _ in 0..<100 where tab.webView.isLoading || tab.webView.url == nil { try await Task.sleep(for: .milliseconds(50)) }
        model.requestClose(tab)
        for _ in 0..<40 where model.tabs.contains(where: { $0 === tab }) { try await Task.sleep(for: .milliseconds(50)) }
        #expect(!model.tabs.contains { $0 === tab })
        #expect(model.tabs.count == count - 1)
    }

    @Test func closingAWindowAsksEachTabAndClosesThemAll() async throws {
        let model = BrowserWindowModel(isPrivate: true)
        model.newTab()
        model.newTab()
        for tab in model.tabs {
            tab.webView.loadHTMLString("<p>Nothing unsaved</p>", baseURL: URL(string: "https://example.com/"))
        }
        for _ in 0..<100 where model.tabs.contains(where: { $0.webView.isLoading }) { try await Task.sleep(for: .milliseconds(50)) }
        model.requestCloseWindow()
        for _ in 0..<80 where !model.tabs.isEmpty { try await Task.sleep(for: .milliseconds(50)) }
        #expect(model.tabs.isEmpty)
    }
}
