import Foundation
import Testing
@testable import Saker

struct SearchTemplateTests {
    @Test func acceptsWindowsStyleTemplates() {
        #expect(SearchTemplate.canonical("https://Search.Example.COM/find?q={searchTerms}") == "https://search.example.com/find?q={searchTerms}")
        #expect(SearchTemplate.canonical("https://example.com:443/s?lang=en&q={searchTerms}") == "https://example.com/s?lang=en&q={searchTerms}")
        #expect(SearchTemplate.canonical("https://example.com:8443/?q={searchTerms}") == "https://example.com:8443/?q={searchTerms}")
        #expect(SearchTemplate.canonical("https://example.com?q={searchTerms}") == "https://example.com/?q={searchTerms}")
    }

    @Test func refusesWhatWindowsRefuses() {
        let refused = [
            "http://example.com/?q={searchTerms}",              // not HTTPS
            "https://example.com/?q=%s",                        // other placeholder
            "https://example.com/?q={searchTerms}&r={searchTerms}", // two slots
            "https://example.com/{searchTerms}",                // not in the query
            "https://example.com/?q=x{searchTerms}",            // not a whole value
            "https://user:pw@example.com/?q={searchTerms}",     // credentials
            "https://example.com/?q={searchTerms}#top",         // fragment
            "https://example.com/?q={searchTerms}&q=1",         // repeated key
            "https://example.com/../?q={searchTerms}",          // dot segment
            "https://example.com/%2E%2e/?q={searchTerms}",      // encoded dot segment
            "https://example.com/?q={searchTerms}&x={google:baseURL}", // macro
            "https://exa%6dple.com/?q={searchTerms}",           // encoded host
            "https://example.com./?q={searchTerms}",            // trailing dot
            "https://example.com/a b?q={searchTerms}",          // space
            "https://example.com/?q={searchTerms}&x=%7B",       // encoded brace
            "https://example.com/?q={searchTerms}&x=%0A",       // encoded control
            "https://exämple.com/?q={searchTerms}",             // non-ASCII
            "",
        ]
        for template in refused { #expect(SearchTemplate.canonical(template) == nil, "\(template)") }
        let many = (0..<16).map { "k\($0)=v" }.joined(separator: "&")
        #expect(SearchTemplate.canonical("https://example.com/?\(many)&q={searchTerms}") == nil)
    }

    @Test func searchesStayOnTheTemplatesHost() {
        let url = SearchTemplate.resolve("https://example.com/s?q={searchTerms}", query: "a&b=c /evil.com#x")
        #expect(url?.absoluteString == "https://example.com/s?q=a%26b%3Dc%20%2Fevil.com%23x")
        #expect(url?.host() == "example.com")
        #expect(SearchTemplate.resolve("https://example.com/s?q={searchTerms}", query: "") == nil)
        #expect(SearchTemplate.resolve("https://example.com/s?q={searchTerms}", query: "a\u{7}b") == nil)
    }

    @Test func addressBarUsesTheChosenCustomEngine() {
        var settings = BrowserSettings()
        settings.searchProvider = .google
        let engine = CustomSearchEngine(name: "Example", template: "https://example.com/s?q={searchTerms}")
        settings.customSearchEngines = [engine]
        settings.customSearchEngineID = engine.id
        #expect(AddressResolver.resolve("hello world", search: settings.searchTarget)
                == .navigate(URL(string: "https://example.com/s?q=hello%20world")!))
        #expect(settings.searchName == "Example")
        // Addresses are still addresses.
        #expect(AddressResolver.resolve("example.org", search: settings.searchTarget) == .navigate(URL(string: "https://example.org")!))
        // A removed engine never falls back to another provider.
        settings.customSearchEngines = []
        #expect(AddressResolver.resolve("hello", search: settings.searchTarget) == .rejected(AddressResolver.customSearchUnavailable))
    }

    @Test func customEnginesAreSavedAndCheckedWhenLoaded() throws {
        var settings = BrowserSettings()
        let good = CustomSearchEngine(name: "Good", template: "https://example.com/s?q={searchTerms}")
        settings.customSearchEngines = [good, CustomSearchEngine(name: "Bad", template: "http://example.com/?q={searchTerms}")]
        settings.customSearchEngineID = good.id
        let decoded = try JSONDecoder().decode(BrowserSettings.self, from: JSONEncoder().encode(settings))
        #expect(decoded.customSearchEngines == [good])
        #expect(decoded.customSearchEngineID == good.id)
        let old = try JSONDecoder().decode(BrowserSettings.self, from: Data(#"{"searchProvider":"bing"}"#.utf8))
        #expect(old.customSearchEngines.isEmpty && old.searchTarget == .template(SearchProvider.bing.template))
    }

    @Test func popupPermissionsAreRemembered() throws {
        let permission = SitePermission(origin: "https://example.com", kind: .popups, allowed: true)
        let decoded = try JSONDecoder().decode(SitePermission.self, from: JSONEncoder().encode(permission))
        #expect(decoded == permission && decoded.kind.name == "pop-ups")
    }
}
