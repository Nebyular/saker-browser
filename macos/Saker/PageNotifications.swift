import AppKit
import UserNotifications
import WebKit

/// Website notifications (the Notification API), shown by macOS, with Saker's per-site permission, as Windows wires
/// notification permission through site permissions.
///
/// The system WebKit has a Notification object but no public way for an app to grant permission or show what pages
/// post, so a small script in the page's own world puts Saker's Notification in its place. It talks to Saker through a
/// message handler that checks everything: the frame must be the page itself or the same site, asking needs a click
/// (as in Safari) and is shown once per page, nothing shows without the site's permission, and private windows get no
/// notifications. Pages can call the handler themselves; that gives them nothing beyond the same checks.
@MainActor
final class PageNotifications: NSObject, WKScriptMessageHandlerWithReply {
    static let shared = PageNotifications()
    static let messageName = "sakerNotifications"
    static let prefix = "web|"

    static let script = """
    (() => {
      const handler = window.webkit?.messageHandlers?.\(messageName);
      if (typeof window.Notification !== "function" || !handler) return;
      const post = message => handler.postMessage(message);
      let permission = "default";
      post({ kind: "permission" }).then(value => { permission = value; }, () => {});
      const live = new Map();
      let next = 1;
      class Notification extends EventTarget {
        constructor(title, options = {}) {
          super();
          if (arguments.length === 0) throw new TypeError("Failed to construct 'Notification': 1 argument required, but only 0 present.");
          this.title = String(title);
          this.body = String(options.body ?? "");
          this.tag = String(options.tag ?? "");
          this.data = options.data ?? null;
          this.icon = String(options.icon ?? "");
          this.silent = options.silent === true;
          this.dir = options.dir ?? "auto";
          this.lang = options.lang ?? "";
          this.onclick = this.onshow = this.onclose = this.onerror = null;
          const id = Date.now().toString(36) + "-" + next++;
          Object.defineProperty(this, "_sakerID", { value: id });
          live.set(id, this);
          post({ kind: "show", id, title: this.title, body: this.body, tag: this.tag, silent: this.silent })
            .then(shown => this._sakerFire(shown ? "show" : "error"), () => this._sakerFire("error"));
        }
        _sakerFire(type) {
          const event = new Event(type);
          this.dispatchEvent(event);
          const handler = this["on" + type];
          if (typeof handler === "function") handler.call(this, event);
          if (type === "close" || type === "error") live.delete(this._sakerID);
        }
        close() { post({ kind: "close", id: this._sakerID }).catch(() => {}); this._sakerFire("close"); }
        static get permission() { return permission; }
        static get maxActions() { return 0; }
        static requestPermission(callback) {
          const result = post({ kind: "request" }).then(value => { permission = value; return value; }, () => permission);
          if (typeof callback === "function") result.then(callback);
          return result;
        }
      }
      Object.defineProperty(window, "Notification", { value: Notification, configurable: true, writable: true });
      Object.defineProperty(window, "__sakerNotificationEvent", { value: (id, type) => live.get(id)?._sakerFire(type) });
    })();
    """

    /// Adds the script and handler to a configuration Saker creates for a tab.
    static func install(in configuration: WKWebViewConfiguration) {
        let controller = configuration.userContentController
        controller.addUserScript(WKUserScript(source: script, injectionTime: .atDocumentStart, forMainFrameOnly: false, in: .page))
        controller.addScriptMessageHandler(shared, contentWorld: .page, name: messageName)
    }

    /// Notifications on screen: macOS identifier → the tab and the page's own id for it.
    private struct Shown { weak var tab: BrowserTab?; let id: String; let page: URL? }
    private var shown: [String: Shown] = [:]
    /// Sites that have asked already, by tab; each asks at most once.
    private var asked: Set<String> = []

    static func site(of origin: WKSecurityOrigin) -> String {
        SitePermission.origin(scheme: origin.protocol, host: origin.host, port: origin.port)
    }

    /// Notifications need https, or a server on this Mac: anyone on the network can change an http page.
    static func isSecure(_ page: URL) -> Bool {
        page.scheme?.lowercased() == "https" || (page.scheme?.lowercased() == "http" && BrowsingDataRules.httpsUpgrade(of: page) == nil
                                                 && page.host()?.lowercased().hasSuffix(".local") != true)
    }

    private func answer(for site: String, in tab: BrowserTab) -> String {
        // No notifications from private windows, but pages there can't tell: they see a site that hasn't asked.
        if tab.isPrivate { return "default" }
        // A page whose certificate isn't trusted may not be the site the user allowed.
        if tab.hasUntrustedCertificate { return "denied" }
        switch ProfileStore.shared.permission(.notifications, for: site) {
        case true?: return "granted"
        case false?: return "denied"
        case nil: return "default"
        }
    }

    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) async -> (Any?, String?) {
        guard let body = message.body as? [String: Any], let kind = body["kind"] as? String,
              let tab = (message.webView as? SakerWebView)?.tab, tab.window != nil,
              let page = tab.url, Self.isSecure(page) else { return (nil, "Notifications are not available here") }
        let site = Self.site(of: message.frameInfo.securityOrigin)
        // Only the page itself or a frame of the same site.
        let pageSite = SitePermission.origin(scheme: page.scheme ?? "", host: page.host() ?? "", port: page.port ?? 0)
        // A sandboxed page has no site of its own, so it can't be given one's permission.
        guard site == pageSite else { return ("denied", nil) }
        switch kind {
        case "permission":
            return (answer(for: site, in: tab), nil)
        case "request":
            let current = answer(for: site, in: tab)
            let key = "\(tab.id)|\(site)"
            guard current == "default", tab.userActed, !asked.contains(key) else { return (current, nil) }
            asked.insert(key)
            if tab.isPrivate {
                // As long as someone takes to answer Not now.
                try? await Task.sleep(for: .milliseconds(Int.random(in: 1200...3500)))
                return ("default", nil)
            }
            return (await ask(site: site, host: message.frameInfo.securityOrigin.host, tab: tab), nil)
        case "show":
            guard answer(for: site, in: tab) == "granted", let id = body["id"] as? String, id.count <= 64 else { return (false, nil) }
            return (await show(body, id: id, site: site, host: message.frameInfo.securityOrigin.host, tab: tab), nil)
        case "close":
            if let id = body["id"] as? String, let identifier = shown.first(where: { $0.value.id == id && $0.value.tab === tab })?.key {
                UNUserNotificationCenter.current().removeDeliveredNotifications(withIdentifiers: [identifier])
                shown[identifier] = nil
            }
            return (true, nil)
        default:
            return (nil, "Unknown request")
        }
    }

    /// Saker's prompt, as for the camera: Allow, Block or Not now (the default), remembered for the site unless Not now.
    private func ask(site: String, host: String, tab: BrowserTab) async -> String {
        let alert = NSAlert()
        alert.messageText = "Allow notifications from \(host)?"
        alert.informativeText = "\(host) wants to show notifications. You can change this later in Settings › Websites."
        alert.addButton(withTitle: "Allow")
        alert.addButton(withTitle: "Block")
        alert.addButton(withTitle: "Not now")
        alert.buttons[0].keyEquivalent = ""
        alert.buttons[2].keyEquivalent = "\r"
        alert.holdBack(alert.buttons[0])
        let response = await tab.presentSheet(alert)
        switch response {
        case .alertFirstButtonReturn:
            ProfileStore.shared.remember(.notifications, for: site, allowed: true)
            return "granted"
        case .alertSecondButtonReturn:
            ProfileStore.shared.remember(.notifications, for: site, allowed: false)
            return "denied"
        default:
            return "default"
        }
    }

    private func show(_ body: [String: Any], id: String, site: String, host: String, tab: BrowserTab) async -> Bool {
        // Saker's notification delegate (shared with extensions) receives clicks and dismissals.
        _ = ExtensionServices.shared
        let center = UNUserNotificationCenter.current()
        guard (try? await center.requestAuthorization(options: [.alert, .sound])) == true else { return false }
        let content = UNMutableNotificationContent()
        content.title = String((body["title"] as? String ?? "").prefix(200))
        content.subtitle = host
        content.body = String((body["body"] as? String ?? "").prefix(1000))
        content.threadIdentifier = site
        if body["silent"] as? Bool != true { content.sound = .default }
        // A tag replaces the site's earlier notification with the same tag.
        let tag = (body["tag"] as? String).flatMap { $0.isEmpty ? nil : String($0.prefix(64)) }
        let identifier = Self.prefix + site + "|" + (tag.map { "tag:" + $0 } ?? id)
        shown[identifier] = Shown(tab: tab, id: id, page: tab.webView.url)
        do { try await center.add(UNNotificationRequest(identifier: identifier, content: content, trigger: nil)) } catch {
            shown[identifier] = nil
            return false
        }
        return true
    }

    /// From the notification centre: a click brings the tab forward and tells the page; a dismissal closes it.
    func responded(_ identifier: String, action: String) {
        guard let entry = shown[identifier] else { return }
        shown[identifier] = nil
        guard let tab = entry.tab, tab.webView.url == entry.page else { return }
        let type = action == UNNotificationDismissActionIdentifier ? "close" : "click"
        if type == "click" {
            tab.window?.select(tab)
            tab.window?.window?.makeKeyAndOrderFront(nil)
            NSApp.activate()
        }
        tab.webView.callAsyncJavaScript("window.__sakerNotificationEvent?.(id, type)", arguments: ["id": entry.id, "type": type], in: nil, in: .page)
    }

    /// Forgets which sites a closed tab's pages asked for.
    func tabEnded(_ tab: BrowserTab) {
        let prefix = "\(tab.id)|"
        asked = asked.filter { !$0.hasPrefix(prefix) }
    }
}
