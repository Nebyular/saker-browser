import Foundation
import Testing
@testable import Saker

/// The setup wizard's App Store suggestions and store links.
@MainActor
struct SetupCatalogTests {
    @Test func catalogueIsWellFormed() {
        let items = SetupCatalog.all
        #expect(items.count >= 25)
        #expect(Set(items.map(\.appID)).count == items.count, "each App Store page once")
        for item in items {
            #expect(item.match == item.match.lowercased(), "\(item.name): match is lower-case")
            #expect(item.storeURL.scheme == "macappstore" && item.storeURL.host() == "apps.apple.com")
            #expect(item.storeURL.path() == "/app/id\(item.appID)")
            // Once installed, the extension lands on the same step the suggestion is shown on.
            let installed = AvailableExtension(appexPath: "/Applications/x.app", appName: item.name, displayName: item.name)
            #expect(ExtensionKind(of: installed) == item.kind, "\(item.name) is on the right step")
            #expect((item.kind == .other) == !item.group.isEmpty, "\(item.name): everyday extensions have a heading")
        }
        #expect(SetupCatalog.items(.passwordManager).count >= 6)
        #expect(SetupCatalog.items(.adBlocker).count >= 2)
    }

    @Test func storeLinks() {
        #expect(SetupCatalog.storeGallery.absoluteString == "macappstore://apps.apple.com/story/id1377753262")
        #expect(SetupCatalog.firefoxAddOns.host() == AMO.host)
        #expect(SetupCatalog.firefoxAddOns.scheme == "https")
    }
}

/// Saker's version name: plain number, WebKit in brackets.
struct SakerVersionTests {
    @Test func webKitShortVersion() {
        #expect(SakerVersion.shortWebKit("22625.2.8.11.9") == "625.2.8")
        #expect(SakerVersion.shortWebKit("20621.1.15.11.10") == "621.1.15")
        #expect(SakerVersion.shortWebKit("625.2.8") == "625.2.8")
        #expect(SakerVersion.shortWebKit("") == "")
        #expect(SakerVersion.shortWebKit("abc.1") == "")
    }

    @MainActor @Test func runningWebKitIsShown() {
        #expect(!SakerVersion.webKit.isEmpty)
        #expect(SakerVersion.display.contains("(WebKit \(SakerVersion.webKit)"))
        #expect(SakerVersion.display.hasPrefix(SakerVersion.number))
    }
}
