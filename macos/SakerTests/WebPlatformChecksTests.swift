import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// Plays real media (H.264/AAC, VP9/Opus, AAC, Opus, and Media Source streams), makes a WebRTC loopback call and
/// checks a service worker answering requests and serving from its cache, in a web view set up as Saker's tabs are.
/// It needs the check page served by `tools/platform-checks/serve.sh` (which makes the media with ffmpeg) and shows a
/// small window, so it runs only when asked:
///
///     tools/platform-checks/serve.sh &
///     TEST_RUNNER_SAKER_PLATFORM=1 xcodebuild test -project Saker.xcodeproj -scheme Saker -destination 'platform=macOS' \
///         -only-testing:SakerTests/WebPlatformChecksTests
@MainActor
struct WebPlatformChecksTests {
    nonisolated static let enabled = ProcessInfo.processInfo.environment["SAKER_PLATFORM"] == "1"

    @Test(.enabled(if: enabled), .timeLimit(.minutes(3)))
    func runChecks() async throws {
        let configuration = BrowserTab.makeConfiguration()
        // Service workers need stored website data: a store of its own, deleted afterwards.
        let storeID = UUID()
        configuration.websiteDataStore = WKWebsiteDataStore(forIdentifier: storeID)
        configuration.webExtensionController = nil
        let webView = WKWebView(frame: NSRect(x: 0, y: 0, width: 480, height: 360), configuration: configuration)
        // A visible window in front: WebKit does not start video in a hidden or covered window.
        let window = NSWindow(contentRect: NSRect(x: 60, y: 60, width: 480, height: 360), styleMask: [.titled], backing: .buffered, defer: false)
        window.title = "Saker platform checks"
        window.level = .floating
        window.contentView = webView
        window.orderFrontRegardless()
        defer { window.orderOut(nil) }
        webView.load(URLRequest(url: URL(string: "http://127.0.0.1:8765/platform.html")!))

        var results: String?
        for _ in 0..<240 {
            try await Task.sleep(for: .milliseconds(500))
            results = try? await webView.evaluateJavaScript("document.documentElement.dataset.results") as? String
            if results != nil { break }
        }
        webView.load(URLRequest(url: URL(string: "about:blank")!))
        try? await WKWebsiteDataStore.remove(forIdentifier: storeID)
        let text = try #require(results)
        let object = try #require(try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
        for key in object.keys.sorted() {
            let value = object[key].flatMap { try? JSONSerialization.data(withJSONObject: $0, options: [.sortedKeys]) }
            print("PLATFORM \(key) \(value.map { String(decoding: $0, as: UTF8.self) } ?? "?")")
        }
    }
}
