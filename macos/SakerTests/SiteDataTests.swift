import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

@MainActor struct HTTPSignInsTests {
    private func space(_ host: String = "nas.example", port: Int = 443, realm: String = "Files") -> URLProtectionSpace {
        URLProtectionSpace(host: host, port: port, protocol: "https", realm: realm, authenticationMethod: NSURLAuthenticationMethodHTTPBasic)
    }

    @Test func signInsStayInTheirStoreUntilCleared() {
        let one = WKWebsiteDataStore.nonPersistent(), two = WKWebsiteDataStore.nonPersistent()
        let given = URLCredential(user: "tester", password: "secret", persistence: .none)
        HTTPSignIns.remember(given, for: space(), in: one)
        #expect(HTTPSignIns.credential(for: space("NAS.example"), in: one) == given)
        #expect(HTTPSignIns.credential(for: space(), in: two) == nil)
        for other in [space("other.example"), space(port: 8443), space(realm: "Admin")] { #expect(HTTPSignIns.credential(for: other, in: one) == nil) }
        HTTPSignIns.remember(given, for: space(), in: two)
        HTTPSignIns.clear(in: one)
        #expect(HTTPSignIns.credential(for: space(), in: one) == nil && HTTPSignIns.credential(for: space(), in: two) == given)
    }
}

@MainActor struct SiteIconSafetyTests {
    private let pixels = Data(repeating: 255, count: SiteIcons.side * SiteIcons.side * 4)
    private func folder() -> URL { FileManager.default.temporaryDirectory.appendingPathComponent("saker-icons-\(UUID().uuidString)", isDirectory: true) }
    private func files(_ folder: URL) throws -> Int { try FileManager.default.contentsOfDirectory(atPath: folder.path).count }

    @Test func unencryptedPagesHaveTheirOwnIcons() throws {
        let folder = folder(), icons = SiteIcons(directory: folder, isKept: { _ in true })
        defer { try? FileManager.default.removeItem(at: folder) }
        let secure = URL(string: "https://shop.example/a")!, plain = URL(string: "http://shop.example/a")!
        let image = try #require(SiteIcons.image(fromPixels: pixels))
        _ = icons.keep(image, pixels: pixels, for: try #require(SiteIcons.storageKey(for: plain)))
        #expect(icons.image(for: plain) != nil && icons.image(for: secure) == nil)
        _ = icons.keep(image, pixels: pixels, for: try #require(SiteIcons.storageKey(for: URL(string: "https://www.shop.example/"))))
        #expect(icons.image(for: secure) != nil)
    }

    @Test func clearedOrUnknownSitesKeepNothing() throws {
        let folder = folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let image = try #require(SiteIcons.image(fromPixels: pixels))
        _ = SiteIcons(directory: folder, isKept: { _ in false }).keep(image, pixels: pixels, for: "a.example")
        #expect(try files(folder) == 0)
        let icons = SiteIcons(directory: folder, isKept: { _ in true })
        _ = icons.keep(image, pixels: pixels, for: "a.example")
        icons.clear(since: Date().addingTimeInterval(60))
        #expect(try files(folder) == 1)
        icons.clear(since: .distantPast)
        #expect(try files(folder) == 0 && icons.image(for: URL(string: "https://a.example/")) == nil)
    }

    @Test func anIconThatTakesTooLongIsGivenUp() async throws {
        // Not even starting the web view fits in this.
        let decoder = SiteIconDecoder(timeLimit: .zero)
        let good = "<svg xmlns='http://www.w3.org/2000/svg' width='32' height='32'><rect width='32' height='32' fill='red'/></svg>"
        async let first = decoder.pixels(of: Data(good.utf8), type: "image/svg+xml"), second = decoder.pixels(of: Data(good.utf8), type: "image/svg+xml")
        #expect(await first == nil)
        #expect(await second == nil)
        decoder.timeLimit = .seconds(10)
        #expect(await decoder.pixels(of: Data(good.utf8), type: "image/svg+xml") != nil)
    }
}

@MainActor struct PrivateWindowTracesTests {
    @Test func sourceWindowsCloseWithTheirPrivateWindow() throws {
        let window = BrowserWindowModel(isPrivate: true)
        let tab = try #require(window.selectedTab ?? window.tabs.first)
        func count() -> Int { NSApp.windows.filter { $0.isVisible && $0.title.hasPrefix("Source of https://private-source.example") }.count }
        SourceWindow.show(text: "x", for: URL(string: "https://private-source.example/")!, from: tab)
        if BrowserWindowModel.orderedOpenWindows().contains(window) {
            #expect(count() == 1)
            #expect(NSApp.windows.filter { $0.title.hasPrefix("Source of https://private-source") }.allSatisfy { !$0.isRestorable })
        }
        SourceWindow.close(for: window)
        #expect(count() == 0)
    }
}
