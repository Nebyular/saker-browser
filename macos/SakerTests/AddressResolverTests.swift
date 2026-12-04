import Foundation
import Testing
@testable import Saker

struct AddressResolverTests {
    private func url(_ text: String) -> String? {
        if case .navigate(let url) = AddressResolver.resolve(text, provider: .duckDuckGo) { return url.absoluteString }
        return nil
    }

    @Test func withoutAProviderSearchesAreRefusedButAddressesWork() {
        #expect(AddressResolver.resolve("hello world", provider: nil) == .rejected(AddressResolver.noSearchProvider))
        #expect(AddressResolver.resolve("site:example.com", provider: nil) == .rejected(AddressResolver.noSearchProvider))
        if case .navigate(let target) = AddressResolver.resolve("example.com", provider: nil) {
            #expect(target.absoluteString == "https://example.com")
        } else { Issue.record("expected an address") }
    }

    @Test func emptyOpensBlankPage() {
        #expect(url("   ") == "about:blank")
        #expect(url("about:blank") == "about:blank")
    }

    @Test func fullAddressesLoadAsTyped() {
        #expect(url("https://example.com/a?b=c#d") == "https://example.com/a?b=c#d")
        #expect(url("  http://example.com  ") == "http://example.com")
        #expect(url("HTTPS://Example.com") == "HTTPS://Example.com")
    }

    @Test func hostsGetHTTPS() {
        #expect(url("example.com") == "https://example.com")
        #expect(url("example.com/path?q=1") == "https://example.com/path?q=1")
        #expect(url("localhost") == "https://localhost")
        #expect(url("localhost:8080") == "https://localhost:8080")
        #expect(url("127.0.0.1:3000/x") == "https://127.0.0.1:3000/x")
        #expect(url("[::1]:8080") == "https://[::1]:8080")
        #expect(url("sub.example.org:443") == "https://sub.example.org:443")
    }

    @Test func wordsAreSearches() {
        #expect(url("hello world") == "https://duckduckgo.com/?q=hello%20world")
        #expect(url("saker") == "https://duckduckgo.com/?q=saker")
        #expect(url("a&b=c?") == "https://duckduckgo.com/?q=a%26b%3Dc%3F")
        #expect(url("what is example.com") == "https://duckduckgo.com/?q=what%20is%20example.com")
    }

    @Test func searchOperatorsAreSearches() {
        #expect(url("site:example.com") == "https://duckduckgo.com/?q=site%3Aexample.com")
        #expect(url("filetype:pdf saker") == "https://duckduckgo.com/?q=filetype%3Apdf%20saker")
    }

    @Test func otherSchemesAndCredentialsAreNotSentAnywhere() {
        #expect(AddressResolver.resolve("javascript:alert(1)", provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.resolve("mailto:a@example.com", provider: .duckDuckGo) == .external(URL(string: "mailto:a@example.com")!))
        #expect(AddressResolver.resolve("blob:https://a.test/x", provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.resolve("view-source:https://a.test", provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.resolve("ftp://user:pw@a.test", provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.resolve("data:text/html,hi", provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.resolve("about:config", provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.resolve("https://user:pw@example.com", provider: .duckDuckGo) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.resolve("file:///etc/hosts", provider: .duckDuckGo) == .rejected(AddressResolver.localFilesUnavailable))
    }

    @Test func otherProviders() {
        if case .navigate(let u) = AddressResolver.resolve("a b", provider: .google) {
            #expect(u.absoluteString == "https://www.google.com/search?q=a%20b")
        } else { Issue.record("expected a search") }
    }

    @Test func overlongSearchIsRejected() {
        #expect(AddressResolver.resolve(String(repeating: "a ", count: 1500), provider: .duckDuckGo) == .rejected(AddressResolver.invalidSearch))
    }

    @Test func hostPortDetection() {
        #expect(AddressResolver.isBareHostPort("localhost:1"))
        #expect(!AddressResolver.isBareHostPort("localhost:"))
        #expect(!AddressResolver.isBareHostPort("localhost:99999"))
        #expect(!AddressResolver.isBareHostPort("intranet:80"))
        #expect(!AddressResolver.isBareHostPort("[zz]:80"))
    }
}
