import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// Runs a fixed subset of Web Platform Tests from wpt.live in a web view set up as Saker's tabs are (without
/// extensions, and with throwaway website data), and prints each file's subtest results. It needs the network and
/// shows a small window while it runs, so it runs only when asked:
///
///     TEST_RUNNER_SAKER_WPT=1 xcodebuild test -project Saker.xcodeproj -scheme Saker -destination 'platform=macOS' \
///         -only-testing:SakerTests/WPTSubsetTests
@MainActor
struct WPTSubsetTests {
    nonisolated static let enabled = ProcessInfo.processInfo.environment["SAKER_WPT"] == "1"

    /// One or more files from each major area; every one uses testharness.js.
    static let files = [
        "/dom/nodes/Document-createElement.html", "/dom/nodes/Element-classlist.html", "/dom/nodes/Node-appendChild.html",
        "/dom/nodes/Element-closest.html", "/dom/nodes/ParentNode-querySelector-All.html", "/dom/events/Event-constructors.any.html",
        "/dom/events/EventTarget-addEventListener.any.html", "/dom/abort/event.any.html",
        "/url/url-constructor.any.html", "/url/urlsearchparams-constructor.any.html", "/url/url-setters.any.html",
        "/encoding/textdecoder-labels.any.html", "/encoding/textencoder-constructor-non-utf.any.html", "/encoding/api-basics.any.html",
        "/fetch/api/headers/headers-basic.any.html", "/fetch/api/request/request-structure.any.html",
        "/fetch/api/response/response-static-json.any.html", "/fetch/api/basic/request-headers.any.html",
        "/streams/readable-streams/general.any.html", "/streams/writable-streams/general.any.html",
        "/streams/transform-streams/general.any.html",
        "/WebCryptoAPI/digest/digest.https.any.html", "/WebCryptoAPI/getRandomValues.any.html",
        "/html/webappapis/structured-clone/structured-clone.any.html", "/html/webappapis/timers/negative-settimeout.any.html",
        "/html/webappapis/atob/base64.any.html", "/html/dom/documents/dom-tree-accessors/document.title-01.html",
        "/html/semantics/forms/the-input-element/email.html", "/html/semantics/forms/constraints/form-validation-checkValidity.html",
        "/html/semantics/scripting-1/the-script-element/module/import-meta/import-meta-url.html",
        "/webstorage/storage_local_setitem_quotaexceedederr.window.html", "/webstorage/event_constructor.window.html",
        "/IndexedDB/idbfactory_open.any.html", "/IndexedDB/idbobjectstore_put.any.html", "/xhr/getallresponseheaders.htm",
        "/FileAPI/blob/Blob-constructor.any.html", "/FileAPI/blob/Blob-text.any.html", "/console/console-label-conversion.any.html",
        "/css/cssom/CSSStyleSheet-constructable.html", "/css/css-variables/variable-definition.html",
        "/css/css-color/parsing/color-valid.html", "/css/css-grid/parsing/grid-template-columns-valid.html",
        "/css/css-flexbox/parsing/flex-basis-valid.html", "/intersection-observer/observer-attributes.html",
        "/webmessaging/broadcastchannel/basics.any.html", "/wasm/jsapi/constructor/validate.any.html",
        "/web-locks/query.https.any.html",
    ]

    struct FileResult {
        var path: String
        var harness: String
        var passed = 0, total = 0
        var failures: [String] = []
    }

    final class Collector: NSObject, WKScriptMessageHandler, WKNavigationDelegate {
        var continuation: CheckedContinuation<String?, Never>?
        func finish(_ value: String?) {
            continuation?.resume(returning: value)
            continuation = nil
        }
        func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
            MainActor.assumeIsolated { finish(message.body as? String) }
        }
        func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) { finish(nil) }
        func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) { finish(nil) }
    }

    /// Hooks testharness.js's completion callback in the page's own script world.
    static let hook = """
    (function () {
      function send(tests, status) {
        webkit.messageHandlers.wpt.postMessage(JSON.stringify({ harness: status.status,
          tests: tests.map(function (t) { return { name: t.name, status: t.status, message: t.message || "" }; }) }));
      }
      if (typeof add_completion_callback === "function") add_completion_callback(send);
      else webkit.messageHandlers.wpt.postMessage(JSON.stringify({ harness: -1, tests: [] }));
    })();
    """

    @Test(.enabled(if: enabled), .timeLimit(.minutes(30)))
    func runSubset() async throws {
        let configuration = BrowserTab.makeConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.webExtensionController = nil
        let collector = Collector()
        configuration.userContentController.add(collector, contentWorld: .page, name: "wpt")
        configuration.userContentController.addUserScript(WKUserScript(source: Self.hook, injectionTime: .atDocumentEnd,
                                                                        forMainFrameOnly: true, in: .page))
        let webView = WKWebView(frame: NSRect(x: 0, y: 0, width: 800, height: 600), configuration: configuration)
        webView.navigationDelegate = collector
        // A visible window, so the page is not throttled as hidden.
        let window = NSWindow(contentRect: NSRect(x: 40, y: 40, width: 800, height: 600), styleMask: [.titled], backing: .buffered, defer: false)
        window.title = "Saker WPT subset"
        window.level = .floating
        window.contentView = webView
        window.orderFrontRegardless()
        defer { window.orderOut(nil) }

        let names = ["PASS", "FAIL", "TIMEOUT", "NOTRUN", "PRECONDITION_FAILED"]
        var results: [FileResult] = []
        for path in Self.files {
            let body: String? = await withCheckedContinuation { continuation in
                collector.continuation = continuation
                webView.load(URLRequest(url: URL(string: "https://wpt.live\(path)")!))
                Task { @MainActor in
                    try? await Task.sleep(for: .seconds(90))
                    if collector.continuation != nil { collector.finish(nil) }
                }
            }
            var result = FileResult(path: path, harness: "ERROR")
            if let body, let data = body.data(using: .utf8),
               let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
               let tests = object["tests"] as? [[String: Any]], let harness = object["harness"] as? Int {
                result.harness = harness == 0 ? "OK" : harness == -1 ? "NO HARNESS" : ["OK", "ERROR", "TIMEOUT", "PRECONDITION_FAILED"][min(harness, 3)]
                result.total = tests.count
                for test in tests {
                    let status = test["status"] as? Int ?? 1
                    if status == 0 { result.passed += 1 } else {
                        result.failures.append("\(names[min(status, 4)]): \(test["name"] as? String ?? "?")")
                    }
                }
            }
            results.append(result)
            print("WPT \(result.harness) \(result.passed)/\(result.total) \(path)")
            for failure in result.failures.prefix(10) { print("WPT   \(failure.prefix(160))") }
        }
        let passed = results.reduce(0) { $0 + $1.passed }, total = results.reduce(0) { $0 + $1.total }
        let harnessOK = results.filter { $0.harness == "OK" }.count
        print("WPT SUMMARY files=\(results.count) harnessOK=\(harnessOK) subtests=\(passed)/\(total)")
        #expect(total > 0)
    }
}
