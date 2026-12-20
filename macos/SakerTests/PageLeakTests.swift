import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// Security review M3, M4 and M5: what pages and extensions can learn or trigger.
@MainActor
struct PageLeakTests {
    private func load(_ html: String, in webView: WKWebView) async throws {
        webView.loadHTMLString(html, baseURL: URL(string: "https://example.com/"))
        for _ in 0..<100 where webView.isLoading || webView.url == nil { try await Task.sleep(for: .milliseconds(50)) }
        try await Task.sleep(for: .milliseconds(100))
    }

    // MARK: M5 Fill Address

    @Test func fillAddressFillsOnlyVisibleFieldsOfTheFocusedForm() async throws {
        let webView = WKWebView(frame: NSRect(x: 0, y: 0, width: 800, height: 600))
        try await load("""
        <style>body { margin: 0 } input { display: block; width: 200px; height: 24px; margin: 4px }</style>
        <form id="shown">
          <input id="email" autocomplete="email">
          <input id="org" autocomplete="organization">
          <input id="given" autocomplete="given-name" style="opacity: 0">
          <input id="family" autocomplete="family-name" style="position: absolute; left: -9999px">
          <input id="tel" autocomplete="tel" style="width: 1px; height: 1px">
          <div style="width: 1px; height: 1px; overflow: hidden"><input id="street" autocomplete="street-address"></div>
          <div aria-hidden="true"><input id="city" autocomplete="address-level2"></div>
          <input id="postcode" autocomplete="postal-code">
          <div style="position: absolute; left: 0; top: 0; width: 800px; height: 600px; background: white"></div>
          <input id="country" autocomplete="country-name" style="visibility: hidden">
          <input id="region" autocomplete="address-level1" disabled>
        </form>
        <form><input id="other" autocomplete="name"></form>
        <script>document.getElementById("email").focus()</script>
        """, in: webView)
        // The cover hides everything but the first two fields, so raise them above it.
        _ = try await webView.evaluateJavaScript("""
            for (const id of ["email", "org"]) { const f = document.getElementById(id); f.style.position = "relative"; f.style.zIndex = 2 }
            document.getElementById("email").focus(); true
            """)
        var card = AddressCard()
        card.givenName = "Jane"; card.familyName = "Citizen"; card.organisation = "Example"; card.email = "jane@example.com"
        card.phone = "+61 400 000 000"; card.addressLine1 = "1 Example Street"; card.city = "Sydney"; card.region = "NSW"
        card.postcode = "2000"; card.country = "Australia"
        let result = try await webView.callAsyncJavaScript(AddressBook.fillScript, arguments: ["values": card.fillValues],
                                                           in: nil, contentWorld: AddressBook.fillWorld)
        #expect((result as? NSNumber)?.intValue == 2)
        let values = try await webView.evaluateJavaScript("""
            JSON.stringify(Object.fromEntries([...document.querySelectorAll("input")].map(f => [f.id, f.value])))
            """) as? String
        let filled = try JSONSerialization.jsonObject(with: Data((values ?? "{}").utf8)) as? [String: String] ?? [:]
        #expect(filled["email"] == "jane@example.com" && filled["org"] == "Example")
        for id in ["given", "family", "tel", "street", "city", "postcode", "country", "region", "other"] {
            #expect(filled[id] == "", "\(id) should not be filled")
        }
    }

    @Test func fillAddressNeedsAFocusedField() async throws {
        let webView = WKWebView(frame: NSRect(x: 0, y: 0, width: 800, height: 600))
        try await load("<form><input autocomplete=email style='width:200px;height:24px'></form>", in: webView)
        var card = AddressCard()
        card.email = "jane@example.com"
        let result = try await webView.callAsyncJavaScript(AddressBook.fillScript, arguments: ["values": card.fillValues],
                                                           in: nil, contentWorld: AddressBook.fillWorld)
        #expect((result as? NSNumber)?.intValue == -1)
    }

    // MARK: M4 Picture in picture

    final class Recorder: NSObject, WKScriptMessageHandler {
        var messages: [String] = []
        func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
            MainActor.assumeIsolated { if let body = message.body as? String { messages.append(body) } }
        }
    }

    @Test func pagesCannotFakePictureInPictureEvents() async throws {
        let configuration = WKWebViewConfiguration()
        let world = WKContentWorld.world(name: "Saker picture in picture test")
        let recorder = Recorder()
        configuration.userContentController.addUserScript(WKUserScript(source: PictureInPicture.eventScript, injectionTime: .atDocumentStart,
                                                                       forMainFrameOnly: false, in: world))
        configuration.userContentController.add(recorder, contentWorld: world, name: "sakerPictureInPicture")
        let webView = WKWebView(frame: NSRect(x: 0, y: 0, width: 400, height: 300), configuration: configuration)
        try await load("""
        <video id="v"></video>
        <script>
          const video = document.getElementById("v");
          for (const name of ["enterpictureinpicture", "leavepictureinpicture"]) {
            video.dispatchEvent(new Event(name, { bubbles: true }));
            document.dispatchEvent(new Event(name));
          }
        </script>
        """, in: webView)
        try await Task.sleep(for: .milliseconds(200))
        #expect(recorder.messages.isEmpty)
    }

    @Test func onlyAReturnAfterARealEntryBringsTheTabForward() {
        #expect(PictureInPicture.action(for: "return", isMainFrame: true, wasInPictureInPicture: false) == .setState(false))
        #expect(PictureInPicture.action(for: "return", isMainFrame: false, wasInPictureInPicture: true) == .setState(false))
        #expect(PictureInPicture.action(for: "return", isMainFrame: true, wasInPictureInPicture: true) == .returnToTab)
        #expect(PictureInPicture.action(for: "enter", isMainFrame: false, wasInPictureInPicture: false) == .setState(true))
        #expect(PictureInPicture.action(for: "leave", isMainFrame: true, wasInPictureInPicture: true) == .setState(false))
        #expect(PictureInPicture.action(for: "other", isMainFrame: true, wasInPictureInPicture: true) == PictureInPicture.Action.none)
    }

    // MARK: M3 Private downloads

    @Test func privateDownloadsStayInTheirWindowAndFromOtherExtensions() throws {
        let privateWindow = BrowserWindowModel(isPrivate: true)
        let otherPrivate = BrowserWindowModel(isPrivate: true)
        let file = URL(fileURLWithPath: "/tmp/saker-private-download.txt")
        let ordinary = DownloadItem(savedFile: file, source: URL(string: "https://example.com/a"))
        let secret = DownloadItem(savedFile: file, source: URL(string: "https://example.com/secret"), privateWindow: privateWindow)
        #expect(secret.isPrivate && !ordinary.isPrivate)
        #expect(ordinary.isListed(in: nil) && ordinary.isListed(in: privateWindow))
        #expect(secret.isListed(in: privateWindow))
        #expect(!secret.isListed(in: otherPrivate) && !secret.isListed(in: nil))

        #expect(ExtensionDataServices.downloadItem(secret)["incognito"] as? Bool == true)
        #expect(ExtensionDataServices.downloadItem(ordinary)["incognito"] as? Bool == false)
        let items = [secret, ordinary]
        let hidden = try ExtensionDataServices.downloads("downloads.search", [[String: Any]()], privateAccess: false, items: items) as? [[String: Any]]
        #expect(hidden?.compactMap { $0["id"] as? Int } == [ordinary.extensionID])
        #expect(throws: (any Error).self) {
            try ExtensionDataServices.downloads("downloads.show", [secret.extensionID], privateAccess: false, items: items)
        }
        let shown = try ExtensionDataServices.downloads("downloads.search", [[String: Any]()], privateAccess: true, items: items) as? [[String: Any]]
        #expect(shown?.compactMap { $0["id"] as? Int } == [secret.extensionID, ordinary.extensionID])
    }
}
