import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// Lists the extension APIs the system WebKit gives an extension in Saker: a probe extension asking for every
/// permission reports each `browser.<namespace>` and its members from its background page, and what its content
/// scripts see. Used to judge which Firefox add-ons can work. Runs only when asked:
///
///     TEST_RUNNER_SAKER_EXT_SURFACE=1 xcodebuild test -project Saker.xcodeproj -scheme Saker -destination 'platform=macOS' \
///         -only-testing:SakerTests/ExtensionAPISurfaceTests
@MainActor
struct ExtensionAPISurfaceTests {
    nonisolated static let enabled = ProcessInfo.processInfo.environment["SAKER_EXT_SURFACE"] == "1"

    static let permissions = [
        "<all_urls>", "activeTab", "alarms", "bookmarks", "browsingData", "clipboardRead", "clipboardWrite",
        "contextMenus", "contextualIdentities", "cookies", "declarativeNetRequest", "declarativeNetRequestWithHostAccess",
        "declarativeNetRequestFeedback", "dns", "downloads", "find", "geolocation", "history", "identity", "idle",
        "management", "menus", "nativeMessaging", "notifications", "pageCapture", "privacy", "proxy", "scripting",
        "search", "sessions", "storage", "tabHide", "tabs", "theme", "topSites", "unlimitedStorage", "webNavigation",
        "webRequest", "webRequestBlocking", "webRequestFilterResponse",
    ]

    static let surface = """
    function surface() {
      const api = globalThis.browser ?? globalThis.chrome;
      const out = {};
      const names = o => { const s = new Set(); for (let p = o; p && p !== Object.prototype; p = Object.getPrototypeOf(p))
        for (const k of Object.getOwnPropertyNames(p)) if (k !== "constructor") s.add(k); for (const k in o) s.add(k); return [...s].sort(); };
      if (!api) return { error: "no browser object" };
      for (const ns of names(api)) {
        let value; try { value = api[ns]; } catch (e) { out[ns] = "throws"; continue; }
        if (value && typeof value === "object") {
          const members = {};
          for (const m of names(value)) { try { const v = value[m]; members[m] = v && typeof v === "object" && typeof v.addListener === "function" ? "event" : typeof v; } catch { members[m] = "throws"; } }
          out[ns] = members;
        } else out[ns] = typeof value;
      }
      return out;
    }
    """

    func makeProbe(manifestVersion: Int) throws -> URL {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-probe-\(manifestVersion)-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        var manifest: [String: Any] = [
            "manifest_version": manifestVersion, "name": "Saker API probe", "version": "1.0",
            "browser_specific_settings": ["gecko": ["id": "probe@saker.test"]],
            "content_scripts": [["matches": ["<all_urls>"], "js": ["content.js"], "run_at": "document_end"]],
            "options_ui": ["page": "options.html"],
            // Keys some APIs appear only with.
            "commands": ["probe": ["suggested_key": ["default": "Ctrl+Shift+Y"], "description": "Probe"]],
            "devtools_page": "options.html",
            "sidebar_action": ["default_panel": "options.html"],
            "omnibox": ["keyword": "probe"],
            "description": "Lists the extension APIs available in Saker.",
        ]
        if manifestVersion == 2 {
            manifest["permissions"] = Self.permissions
            manifest["background"] = ["scripts": ["background.js"], "persistent": false]
            manifest["browser_action"] = ["default_title": "Probe"]
            manifest["page_action"] = ["default_title": "Probe"]
        } else {
            manifest["permissions"] = Self.permissions.filter { $0 != "<all_urls>" && $0 != "webRequestBlocking" } + ["offscreen", "sidePanel", "userScripts"]
            manifest["host_permissions"] = ["<all_urls>"]
            manifest["background"] = ["scripts": ["background.js"]]
            manifest["action"] = ["default_title": "Probe"]
        }
        try JSONSerialization.data(withJSONObject: manifest).write(to: folder.appendingPathComponent("manifest.json"))
        try (Self.surface + """

        (globalThis.browser ?? globalThis.chrome).runtime.onMessage.addListener((message, sender, reply) => {
          if (message === "probe") { reply(surface()); return true; }
        });
        """).write(to: folder.appendingPathComponent("background.js"), atomically: true, encoding: .utf8)
        try (Self.surface + """

        (async () => {
          const api = globalThis.browser ?? globalThis.chrome;
          document.documentElement.dataset.probe = JSON.stringify({ content: surface(), background: "waiting" });
          let background;
          try { background = await Promise.race([api.runtime.sendMessage("probe"),
            new Promise(r => setTimeout(() => r({ error: "no reply in 8 s" }), 8000))]); } catch (e) { background = { error: String(e) }; }
          document.documentElement.dataset.probe = JSON.stringify({ background, content: surface() });
        })();
        """).write(to: folder.appendingPathComponent("content.js"), atomically: true, encoding: .utf8)
        try "<!doctype html><title>Options</title><script src=\"options.js\"></script>".write(to: folder.appendingPathComponent("options.html"), atomically: true, encoding: .utf8)
        try (Self.surface + """

        (async () => {
          const result = surface();
          const api = globalThis.browser ?? globalThis.chrome;
          try { api.webRequest.onBeforeRequest.addListener(() => ({ cancel: true }), { urls: ["<all_urls>"] }, ["blocking"]);
                result.__blockingListener = "accepted"; } catch (e) { result.__blockingListener = "throws: " + e.message; }
          // Saker's own answers (present only after Saker prepares the package).
          const check = async (name, call) => { try { result["__" + name] = JSON.stringify(await call()); } catch (e) { result["__" + name] = "error: " + e.message; } };
          await check("getBrowserInfo", () => browser.runtime.getBrowserInfo());
          await check("getSelf", async () => (await browser.management.getSelf()).name);
          await check("managed", () => browser.storage.managed.get());
          await check("register", async () => typeof (await browser.contentScripts.register({ matches: ["https://example.com/*"], js: [{ file: "content.js" }] })).unregister);
          await check("setBadgeTextColor", () => browser.browserAction.setBadgeTextColor({ color: "white" }).then(() => "ok"));
          // Saker's services (present only after Saker prepares the package; calls need Saker's app, not this test).
          result.__services = JSON.stringify(["bookmarks.getTree", "history.search", "sessions.getRecentlyClosed", "topSites.get",
            "downloads.search", "management.getAll", "browsingData.remove", "dns.resolve", "identity.launchWebAuthFlow",
            "commands.update", "runtime.getContexts", "runtime.requestUpdateCheck", "tabs.captureTab", "pageAction.show"]
            .filter(name => { const [ns, m] = name.split("."); try { return typeof browser[ns]?.[m] !== "function"; } catch { return true; } }));
          result.__events = JSON.stringify(["webNavigation.onHistoryStateUpdated", "webNavigation.onCreatedNavigationTarget",
            "history.onVisited", "bookmarks.onCreated", "downloads.onCreated"]
            .filter(name => { const [ns, m] = name.split("."); try { return typeof browser[ns]?.[m]?.addListener !== "function"; } catch { return true; } }));
          try { result.__redirect = browser.identity.getRedirectURL("cb"); } catch (e) { result.__redirect = "error: " + e.message; }
          try {
            result.__runtimeDebug = `same=${browser.runtime === browser.runtime} own=${Object.getOwnPropertyNames(browser.runtime).length} ext=${Object.isExtensible(browser.runtime)} define=${Reflect.defineProperty(browser.runtime, "probeMember", { value: 1, configurable: true })} read=${browser.runtime.probeMember}`;
          } catch (e) { result.__runtimeDebug = "error " + e.message; }
          document.documentElement.dataset.probe = JSON.stringify(result);
        })();
        """)
            .write(to: folder.appendingPathComponent("options.js"), atomically: true, encoding: .utf8)
        return folder
    }

    /// 2 and 3: the manifest versions as WebKit sees them; 4: version 2 prepared by Saker, with its added script.
    @Test(.enabled(if: enabled), .serialized, .timeLimit(.minutes(2)), arguments: [2, 3, 4])
    func reportSurface(manifestVersion probe: Int) async throws {
        let manifestVersion = probe == 4 ? 2 : probe
        let folder = try makeProbe(manifestVersion: manifestVersion)
        if probe == 4 { _ = try ExtensionPackage.prepare(folder) }
        defer { try? FileManager.default.removeItem(at: folder) }
        let webExtension = try await WKWebExtension(resourceBaseURL: folder)
        print("SURFACE MV\(manifestVersion) manifest errors: \(webExtension.errors.map(\.localizedDescription))")
        let unsupported = Set(Self.permissions).subtracting(webExtension.requestedPermissions.map(\.rawValue))
            .subtracting(["<all_urls>"])
        print("SURFACE MV\(manifestVersion) permissions WebKit does not recognise: \(unsupported.sorted())")

        let controller = WKWebExtensionController(configuration: .nonPersistent())
        let context = WKWebExtensionContext(for: webExtension)
        for permission in webExtension.requestedPermissions { context.setPermissionStatus(.grantedExplicitly, for: permission) }
        for pattern in webExtension.allRequestedMatchPatterns { context.setPermissionStatus(.grantedExplicitly, for: pattern) }
        context.setPermissionStatus(.grantedExplicitly, for: .allURLs())
        try controller.load(context)
        defer { try? controller.unload(context) }
        try await Task.sleep(for: .seconds(1))
        print("SURFACE MV\(manifestVersion) context errors: \(context.errors.map { ($0 as NSError).code })")

        // An extension page (its options page) has the same API as its background page.
        let configuration = try #require(context.webViewConfiguration)
        let webView = WKWebView(frame: NSRect(x: 0, y: 0, width: 400, height: 300), configuration: configuration)
        let window = NSWindow(contentRect: NSRect(x: 40, y: 40, width: 400, height: 300), styleMask: [.titled], backing: .buffered, defer: false)
        window.contentView = webView
        window.orderFrontRegardless()
        defer { window.orderOut(nil) }
        webView.load(URLRequest(url: try #require(context.optionsPageURL)))

        var result: String?
        for _ in 0..<100 {
            try await Task.sleep(for: .milliseconds(200))
            result = try? await webView.evaluateJavaScript("document.documentElement.dataset.probe") as? String
            if result != nil { break }
        }
        print("SURFACE MV\(probe) JSON \(result ?? "none")")
        #expect(result != nil)
    }
}
