import WebKit

/// Pop-ups a page opens without a click are blocked by WebKit (`javaScriptCanOpenWindowsAutomatically` is off).
/// This tells the tab when that happens, so it can say so and offer to open the pop-up or allow the site's pop-ups,
/// as Windows does.
///
/// WebKit reports no blocked pop-ups publicly, so a small script in the page notices `window.open` returning
/// nothing outside a click. It runs in the page's own world (it has to see the page's `window.open`), so a page could
/// also send the message itself; that only shows the notice, and opening anything still takes the user's click.
@MainActor
final class PopupBlocking: NSObject, WKScriptMessageHandler {
    static let shared = PopupBlocking()
    static let messageName = "sakerPopupBlocked"

    static let script = """
    (function () {
      var open = window.open;
      if (typeof open !== "function") return;
      window.open = function (url) {
        var result = open.apply(this, arguments);
        var active = navigator.userActivation ? navigator.userActivation.isActive : false;
        if (result === null && !active) {
          try { webkit.messageHandlers.\(messageName).postMessage(url === undefined || url === null ? "" : String(url)); } catch (e) {}
        }
        return result;
      };
    })();
    """

    /// Adds the script and message handler to a configuration Saker creates for a tab.
    static func install(in configuration: WKWebViewConfiguration) {
        let controller = configuration.userContentController
        controller.addUserScript(WKUserScript(source: script, injectionTime: .atDocumentStart, forMainFrameOnly: false, in: .page))
        controller.add(shared, contentWorld: .page, name: messageName)
    }

    /// The site's remembered answer for pop-ups, from the profile, or only from the window in a private window.
    static func allowed(_ site: String, in tab: BrowserTab) -> Bool {
        // A page whose certificate isn't trusted may not be the site the user allowed.
        if tab.hasUntrustedCertificate { return false }
        if tab.isPrivate { return (tab.window?.privatePermissions[site + " " + SitePermissionKind.popups.rawValue] ?? ProfileStore.shared.defaultPermission(.popups)) == true }
        return ProfileStore.shared.permission(.popups, for: site) == true
    }

    nonisolated func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        MainActor.assumeIsolated {
            guard let tab = (message.webView as? SakerWebView)?.tab, let text = message.body as? String, text.count <= 8192 else { return }
            let base = message.frameInfo.request.url ?? message.webView?.url
            let target = text.isEmpty ? nil : URL(string: text, relativeTo: base)?.absoluteURL
            tab.popupWasBlocked(target, from: message.frameInfo)
        }
    }
}

extension BrowserTab {
    /// A pop-up this page tried to open without a click.
    struct BlockedPopup: Equatable {
        /// The page's site (scheme, host and port), for "Always Allow".
        var site: String
        var host: String
        /// The latest blocked address, if it is an ordinary web page Saker may open.
        var url: URL?
        var count = 1
        /// The frame that tried, so WebKit opens the pop-up as that page's own.
        var frame: WKFrameInfo?
    }

    /// The notice names the page on screen; pop-ups its other sites' frames try to open are blocked without one.
    func popupWasBlocked(_ target: URL?, from frame: WKFrameInfo) {
        guard let page = url, let scheme = page.scheme?.lowercased(), scheme == "http" || scheme == "https",
              let host = page.host() else { return }
        let site = SitePermission.origin(scheme: scheme, host: host, port: page.port ?? 0)
        guard PageNotifications.site(of: frame.securityOrigin) == site else { return }
        let url = target.flatMap { BrowsingDataRules.isRecordable($0) ? $0 : nil }
        if var blocked = blockedPopup, blocked.site == site {
            blocked.count += 1
            blocked.frame = frame
            if let url { blocked.url = url }
            blockedPopup = blocked
        } else {
            blockedPopup = BlockedPopup(site: site, host: host, url: url, frame: frame)
        }
    }

    /// Opens the blocked pop-up's page in a tab after this one, because the user asked.
    func openBlockedPopup() {
        guard let blocked = blockedPopup, let url = blocked.url, let frame = blocked.frame else { return }
        blockedPopup = nil
        // Opened by the page itself, so the pop-up's site sees where the request came from. WebKit takes a script Saker
        // runs for the user as a click.
        let preferences = webView.configuration.preferences, allowed = preferences.javaScriptCanOpenWindowsAutomatically
        preferences.javaScriptCanOpenWindowsAutomatically = true
        opensPopupForUser = true
        Task {
            _ = try? await webView.callAsyncJavaScript("window.open(address)", arguments: ["address": url.absoluteString], in: frame, contentWorld: SiteIcons.world)
            opensPopupForUser = false
            if !allowed { applyPopupPermission() }
        }
    }

    /// Lets this site open pop-ups from now on, and opens the one just blocked.
    func allowPopups() {
        guard let blocked = blockedPopup else { return }
        if isPrivate {
            window?.privatePermissions[blocked.site + " " + SitePermissionKind.popups.rawValue] = true
        } else {
            ProfileStore.shared.remember(.popups, for: blocked.site, allowed: true)
        }
        applyPopupPermission()
        if blocked.url != nil { openBlockedPopup() } else { blockedPopup = nil }
    }

    /// Lets the page on screen open windows without a click only if the user allowed it for its site.
    func applyPopupPermission() {
        var allowed = false
        if let page = url, let scheme = page.scheme?.lowercased(), scheme == "http" || scheme == "https", let host = page.host() {
            allowed = PopupBlocking.allowed(SitePermission.origin(scheme: scheme, host: host, port: page.port ?? 0), in: self)
        }
        let preferences = webView.configuration.preferences
        if preferences.javaScriptCanOpenWindowsAutomatically != allowed { preferences.javaScriptCanOpenWindowsAutomatically = allowed }
    }
}
