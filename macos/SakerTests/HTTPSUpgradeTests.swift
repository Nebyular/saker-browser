import Foundation
import Testing
@testable import Saker

struct HTTPSUpgradeTests {
    private func upgrade(_ text: String) -> String? {
        BrowsingDataRules.httpsUpgrade(of: URL(string: text)!)?.absoluteString
    }

    @Test func httpPagesAreTriedOverHTTPS() {
        #expect(upgrade("http://example.com/a?b=1#c") == "https://example.com/a?b=1#c")
        #expect(upgrade("http://example.com:80/") == "https://example.com/")
        #expect(upgrade("http://example.com:8080/") == "https://example.com:8080/")
    }

    @Test func secureLocalAndOtherAddressesAreLeftAlone() {
        #expect(upgrade("https://example.com/") == nil)
        #expect(upgrade("http://localhost:3000/") == nil)
        #expect(upgrade("http://app.localhost/") == nil)
        #expect(upgrade("http://127.0.0.1:8765/") == nil)
        #expect(upgrade("http://[::1]:8080/") == nil)
        #expect(upgrade("http://printer.local/") == nil)
        #expect(upgrade("ftp://example.com/") == nil)
    }
}
