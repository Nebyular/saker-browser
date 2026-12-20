import Foundation
import Testing
import WebKit
@testable import Saker

/// H1 and M7 of the 2026-12-06 security review: the bar shows the page on screen, never one a page only started.
@MainActor
struct AddressBarTests {
    /// Checks `condition` up to `seconds` × 20 times, 50 ms apart. Counting checks rather than reading the clock keeps
    /// the wait fair when the app's main thread is busy for a while (the test host restores the user's session).
    private func waitUntil(_ seconds: Double = 30, _ condition: () -> Bool) async {
        for _ in 0..<Int(seconds * 20) {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(50))
        }
    }

    @Test func pageStartedNavigationDoesNotChangeTheAddress() async throws {
        let tab = BrowserTab()
        tab.webView.loadHTMLString("<p>here</p>", baseURL: URL(string: "https://first.example/")!)
        await waitUntil { tab.url?.host() == "first.example" && !tab.isLoading }
        #expect(tab.url?.host() == "first.example")
        // An address that never answers (a non-routable IP): WebKit's own url switches to it at once.
        _ = try? await tab.webView.evaluateJavaScript("location.href = 'http://10.255.255.1:81/login'")
        await waitUntil(30) { tab.webView.url?.host() == "10.255.255.1" }
        #expect(tab.webView.url?.host() == "10.255.255.1")
        try await Task.sleep(for: .seconds(1))
        #expect(tab.url?.host() == "first.example")
        #expect(tab.displayHost == "first.example" || tab.failure != nil)
        // However the load ends, the tab keeps the page on screen's address.
        tab.webView.stopLoading()
        await waitUntil(30) { !tab.webView.isLoading }
        #expect(tab.url?.host() == "first.example")
    }

    @Test func sameDocumentChangesStillShow() async throws {
        let tab = BrowserTab()
        tab.webView.loadHTMLString("<p>here</p>", baseURL: URL(string: "https://first.example/a")!)
        await waitUntil { tab.url?.host() == "first.example" && !tab.isLoading }
        _ = try? await tab.webView.evaluateJavaScript("history.pushState({}, '', '/b'); location.hash = 'c'")
        await waitUntil(30) { tab.url?.path() == "/b" && tab.url?.fragment == "c" }
        #expect(tab.url?.absoluteString == "https://first.example/b#c")
    }

    @Test func onlySameSiteChangesShowWithoutACommit() {
        let page = URL(string: "https://bank.example/a")!
        #expect(BrowserTab.sameSite(URL(string: "https://bank.example/b#c")!, page))
        #expect(!BrowserTab.sameSite(URL(string: "https://accounts.example/")!, page))
        #expect(!BrowserTab.sameSite(URL(string: "https://bank.example:81/")!, page))
        #expect(!BrowserTab.sameSite(URL(string: "http://bank.example/a")!, page))
        #expect(!BrowserTab.sameSite(page, nil))
    }

    @Test func userInformationIsNeverShown() {
        let url = URL(string: "https://www.paypal.com.secure-login:pw@evil.example/path")!
        #expect(BrowserTab.withoutUserInfo(url) == "https://evil.example/path")
        #expect(BrowserTab.withoutUserInfo(URL(string: "https://example.com/a")!) == "https://example.com/a")
    }
}
