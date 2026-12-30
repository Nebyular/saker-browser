import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// Smaller page findings from the 0.1.2 scan: prompts that could mislead, and choices that reached further than meant.
@MainActor struct PageLowFindingsTests {
    /// With several extensions pinned, the address bar shrinks so the buttons stay out of the overflow menu.
    @Test func addressBarMakesRoomForButtons() {
        #expect(ExtensionToolbar.addressWidth(window: 1200, extensions: 0, pinned: 0) == 640)
        #expect(ExtensionToolbar.addressWidth(window: 1200, extensions: 6, pinned: 6) == 240)
        #expect(ExtensionToolbar.addressWidth(window: 1000, extensions: 0, pinned: 0) == 490)
        #expect(ExtensionToolbar.addressWidth(window: 480, extensions: 0, pinned: 0) == 240)
        #expect(ExtensionToolbar.addressWidth(window: 2400, extensions: 6, pinned: 6) == 640)
    }

    // F261
    @Test func signInDetailsAreRefusedWithoutASchemeToo() {
        for text in ["bank.com@evil.example", "www.paypal.com@evil.example/signin"] {
            #expect(AddressResolver.resolve(text, provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress), "\(text)")
        }
        #expect(AddressResolver.resolve("example.com/a@b", provider: .duckDuckGo) == .navigate(URL(string: "https://example.com/a@b")!))
    }

    // F76, F101
    @Test func textFromPagesStaysOnOneLine() {
        #expect(BrowserTab.plainText("Shop\nSHA-256: AA:BB\u{2028}x", limit: 100) == "Shop SHA-256: AA:BB x")
        #expect(BrowserTab.plainText("a\u{202E}gpj.exe\u{200B}", limit: 100) == "a gpj.exe")
        #expect(BrowserTab.plainText(String(repeating: "a", count: 50), limit: 10) == String(repeating: "a", count: 10) + "…")
        #expect(BrowserTab.plainText("Müller 日本", limit: 100) == "Müller 日本")
    }

    // F145
    @Test func everyDataStoreHasItsOwnName() {
        let first = WKWebsiteDataStore.nonPersistent(), second = WKWebsiteDataStore.nonPersistent()
        #expect(first.sakerID == first.sakerID)
        #expect(first.sakerID != second.sakerID)
    }

    // F77, F279
    @Test func continuingToHTTPStaysInItsWindow() {
        let first = WKWebsiteDataStore.nonPersistent(), second = WKWebsiteDataStore.nonPersistent()
        func url(_ text: String) -> URL { URL(string: text)! }
        BrowserTab.allowInsecure(url("http://Plain.example/a"), in: first)
        #expect(BrowserTab.allowsInsecure(url("http://plain.example/b"), in: first))
        #expect(BrowserTab.allowsInsecure(url("http://plain.example:80/"), in: first))
        #expect(!BrowserTab.allowsInsecure(url("http://other.example/"), in: first))
        #expect(!BrowserTab.allowsInsecure(url("http://plain.example/"), in: second))
        // F113: a dead port says nothing about the rest of the site.
        BrowserTab.allowInsecure(url("http://bank.example:81/"), in: first)
        #expect(!BrowserTab.allowsInsecure(url("http://bank.example/"), in: first))
    }

    // F297, F306
    @Test func aBlankWindowAWebsiteOpenedIsNotTheStartPage() {
        let tab = BrowserTab(configuration: WKWebViewConfiguration(), openedByPage: true)
        tab.openerHost = "shop.example"
        #expect(!tab.showsStartPage)
        #expect(tab.displayHost == "Blank page from shop.example")
        tab.endPage()
    }

    // F127
    @Test func notificationsNeedASecurePage() {
        #expect(PageNotifications.isSecure(URL(string: "https://example.com/")!))
        #expect(PageNotifications.isSecure(URL(string: "http://localhost:3000/")!))
        #expect(!PageNotifications.isSecure(URL(string: "http://example.com/")!))
        #expect(!PageNotifications.isSecure(URL(string: "http://printer.local/")!))
    }

    // F126: the click that hid the page's tab isn't the floating window's button.
    @Test func onlyAClickOutsideSakerReturnsFromPictureInPicture() {
        #expect(PictureInPicture.isReturnClick(ago: 0.2, ownClickAgo: 30))
        #expect(!PictureInPicture.isReturnClick(ago: 0.2, ownClickAgo: 0.2))
        #expect(!PictureInPicture.isReturnClick(ago: 5, ownClickAgo: 30))
        // A click after the video came back wasn't on the button.
        #expect(!PictureInPicture.isReturnClick(ago: -0.3, ownClickAgo: 30))
    }

    // F80, F306
    @Test func aNarrowerBarShowsTheHostAgain() throws {
        let store = ProfileStore.shared, before = store.settings
        defer { store.settings = before }
        store.settings.showFullAddress = true
        let tab = BrowserTab(configuration: WKWebViewConfiguration(), openedByPage: true)
        defer { tab.endPage() }
        tab.openerHost = "shop.example"
        let field = AddressTextField(frame: NSRect(x: 0, y: 0, width: 400, height: 24))
        field.showPage(of: tab)
        #expect(field.stringValue == "Blank page from shop.example")
        var resizes = 0
        field.resized = { resizes += 1 }
        field.setFrameSize(NSSize(width: 100, height: 24))
        field.setFrameSize(NSSize(width: 100, height: 30))
        #expect(resizes == 1)
    }

    // F36, F38, F47, F51, F114: a page doesn't inherit the click that opened it.
    @Test func aNewPageStartsWithoutAUserAction() async throws {
        guard !NSWorkspace.shared.isVoiceOverEnabled else { return }
        let model = BrowserWindowModel(isPrivate: true)
        let tab = try #require(model.selectedTab), view = try #require(tab.webView as? SakerWebView)
        defer { tab.endPage() }
        let click = try #require(NSEvent.mouseEvent(with: .leftMouseUp, location: .zero, modifierFlags: [], timestamp: 0, windowNumber: 0,
                                                    context: nil, eventNumber: 0, clickCount: 1, pressure: 0))
        view.mouseUp(with: click)
        #expect(tab.userActed)
        view.loadHTMLString("<p>Next page", baseURL: URL(string: "https://next.example/"))
        for _ in 0..<50 where tab.userActed || tab.url == nil { try await Task.sleep(for: .milliseconds(50)) }
        #expect(tab.url?.host() == "next.example" && view.lastUserAction == nil && !tab.userActed)
    }

    // F36, F38, F47, F51, F52
    @Test func aPageNobodyTouchedHasNoUserAction() throws {
        let model = BrowserWindowModel(isPrivate: true)
        let tab = try #require(model.selectedTab)
        #expect(!tab.userActed || NSWorkspace.shared.isVoiceOverEnabled)
        tab.endPage()
    }
}
