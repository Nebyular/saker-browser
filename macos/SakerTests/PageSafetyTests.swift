import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// Pages posing as other sites, badly timed dialogs, and pages that outlive their tab (0.1.2 scan: F4, F10, F17, F19,
/// F21, F22, F25, F27, F30).
@MainActor struct PageSafetyTests {
    @Test func theBarShowsWhoMadeAPageNotTextThePageChose() {
        func short(_ text: String) -> String { BrowserTab.shortAddress(URL(string: text)!) }
        #expect(short("blob:https://evil.example/0f0f#----https://accounts.google.com/signin") == "evil.example")
        #expect(short("blob:null/0f0f#https://accounts.google.com") == "blob:")
        #expect(short("file:///Users/a/page.html?https://bank.example#https://bank.example") == "file:///Users/a/page.html")
        #expect(short("data:text/html,https://bank.example") == "data:")
    }

    @Test func aCommittedPageIsNamedByItsOwnResponse() {
        let evil = URL(string: "https://evil.example/a")!, bank = URL(string: "https://bank.example/")!
        #expect(BrowserTab.committedAddress(bank, responded: evil) == evil)
        #expect(BrowserTab.committedAddress(URL(string: "https://evil.example/a#top"), responded: evil)?.fragment == "top")
        #expect(BrowserTab.committedAddress(bank, responded: nil) == bank)
        #expect(BrowserTab.committedAddress(nil, responded: evil) == evil)
    }

    @Test func webArchivesAreNotOpened() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let archive = folder.appendingPathComponent("receipt.webarchive"), page = folder.appendingPathComponent("page.html")
        try Data("x".utf8).write(to: archive)
        try Data("<p>x".utf8).write(to: page)
        let link = folder.appendingPathComponent("receipt.html")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: archive)
        #expect(BrowserTab.isWebArchive(archive))
        #expect(BrowserTab.isWebArchive(link))
        #expect(!BrowserTab.isWebArchive(page))
        let model = BrowserWindowModel(isPrivate: true)
        let tab = try #require(model.selectedTab)
        tab.openFile(archive)
        #expect(tab.statusMessage == BrowserTab.webArchiveRefusal)
        #expect(!tab.isLoading)
    }

    @Test func aSignInPromptNamesTheServerAndKeepsItsTextShort() {
        let plain = URLProtectionSpace(host: "a.example", port: 443, protocol: "https", realm: nil, authenticationMethod: nil)
        let odd = URLProtectionSpace(host: "a.example", port: 81, protocol: "http", realm: nil, authenticationMethod: nil)
        #expect(BrowserTab.serverName(plain) == "a.example")
        #expect(BrowserTab.serverName(odd) == "http://a.example:81")
        #expect(BrowserTab.realmText("Bank\n\n\nyour   session") == "Bank your session")
        #expect(BrowserTab.realmText(String(repeating: "x", count: 500))?.count == 81)
        #expect(BrowserTab.realmText(" \n") == nil)
    }

    @Test func aBackgroundTabsDialogWaitsForTheUser() async throws {
        let model = BrowserWindowModel(isPrivate: true)
        let front = try #require(model.selectedTab)
        let back = model.makeTab()
        model.insert(back, after: front, select: false)
        let asked = Task { await back.waitUntilOnScreen() }
        while !back.wantsAttention { await Task.yield() }
        #expect(model.selectedTabID == front.id)
        model.select(back)
        #expect(await asked.value)
        #expect(!back.wantsAttention)

        // A tab closed before the user came to it never shows its dialog.
        let other = model.makeTab()
        model.insert(other, after: front, select: false)
        let never = Task { await other.waitUntilOnScreen() }
        while !other.wantsAttention { await Task.yield() }
        model.close(other)
        #expect(await never.value == false)
    }

    @Test func confirmingACertificateTrustsOnlyTheOneShown() {
        let store = WKWebsiteDataStore.nonPersistent()
        let router = CertificateProblem(host: "router.example", fingerprint: Data([1]), revoked: false)
        CertificateExceptions.add(router, in: store)
        #expect(CertificateExceptions.hasException(for: "router.example", in: store))
        #expect(!CertificateExceptions.hasException(for: "bank.example", in: store))
        // The dialog was about the router; the tab's failure is not that one (here, there is none).
        let tab = BrowserTab()
        tab.trustCertificateAndContinue(from: PageFailure(kind: .certificate, title: "", message: "", action: "",
                                                          url: URL(string: "https://bank.example"),
                                                          certificate: CertificateProblem(host: "bank.example", fingerprint: Data([2]), revoked: false)))
        #expect(!CertificateExceptions.hasException(for: "bank.example", in: tab.webView.configuration.websiteDataStore))
    }

    @Test func aClosedTabsPageStopsAtOnce() async throws {
        let model = BrowserWindowModel(isPrivate: true)
        let first = try #require(model.selectedTab)
        let tab = model.makeTab()
        model.insert(tab, after: first, select: false)
        let webView = tab.webView
        webView.loadHTMLString("<script>window.alive = 1</script>", baseURL: URL(string: "https://a.example/"))
        for _ in 0..<200 where (try? await webView.evaluateJavaScript("window.alive")) as? Int != 1 { try await Task.sleep(for: .milliseconds(25)) }
        #expect(tab.isPrivate)
        model.close(tab)
        #expect(tab.isPrivate)
        var alive: Int? = 1
        for _ in 0..<200 where alive != nil {
            try await Task.sleep(for: .milliseconds(25))
            alive = (try? await webView.evaluateJavaScript("window.alive ?? null")) as? Int
        }
        #expect(alive == nil)
    }
}
