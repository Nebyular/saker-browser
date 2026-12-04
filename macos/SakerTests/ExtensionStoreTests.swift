import Foundation
import Testing
@testable import Saker

struct ExtensionStoreTests {
    @Test func onlyAnExtensionsMainListingCounts() {
        #expect(AMO.listingSlug(URL(string: "https://addons.mozilla.org/en-US/firefox/addon/ublock-origin/")!) == "ublock-origin")
        #expect(AMO.listingSlug(URL(string: "https://addons.mozilla.org/firefox/addon/darkreader/")!) == "darkreader")
        #expect(AMO.listingSlug(URL(string: "https://addons.mozilla.org/en-US/firefox/addon/ublock-origin/?utm_source=x")!) == "ublock-origin")
        for text in [
            "http://addons.mozilla.org/en-US/firefox/addon/ublock-origin/",          // not HTTPS
            "https://addons.mozilla.org.evil.test/en-US/firefox/addon/ublock-origin/", // other host
            "https://addons.mozilla.org:8443/firefox/addon/ublock-origin/",          // other port
            "https://user@addons.mozilla.org/firefox/addon/ublock-origin/",          // credentials
            "https://addons.mozilla.org/en-US/firefox/addon/ublock-origin/versions/", // subpage
            "https://addons.mozilla.org/en-US/firefox/addon/uBlock-Origin/",         // not a slug
            "https://addons.mozilla.org/en-US/firefox/extensions/",
            "https://addons.mozilla.org/en-US/android/addon/ublock-origin/",
        ] { #expect(AMO.listingSlug(URL(string: text)!) == nil, "\(text)") }
    }

    @Test func packagesComeOnlyFromAMOsDownloadPaths() {
        #expect(AMO.isPackage(URL(string: "https://addons.mozilla.org/firefox/downloads/file/4458450/ublock_origin-1.63.2.xpi")!))
        #expect(!AMO.isPackage(URL(string: "http://addons.mozilla.org/firefox/downloads/file/4458450/a.xpi")!))
        #expect(!AMO.isPackage(URL(string: "https://addons.mozilla.org/firefox/downloads/file/0123/a.xpi")!))
        #expect(!AMO.isPackage(URL(string: "https://addons.mozilla.org/firefox/downloads/file/1/a.zip")!))
        #expect(!AMO.isPackage(URL(string: "https://addons.mozilla.org/firefox/downloads/file/1/a%2F.xpi")!))
        #expect(!AMO.isPackage(URL(string: "https://example.com/firefox/downloads/file/1/a.xpi")!))
        #expect(AMO.isDownload(URL(string: "https://addons.mozilla.org/user-media/addons/607454/ublock_origin-1.63.2.xpi")!))
        #expect(!AMO.isDownload(URL(string: "https://addons.mozilla.org/user-media/other/a.xpi")!))
    }
}
