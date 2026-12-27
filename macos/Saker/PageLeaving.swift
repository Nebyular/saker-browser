import AppKit
import WebKit

/// "Leave this page?" before leaving a page with unsaved changes (beforeunload), as on Windows.
///
/// The system WebKit offers this only through private API: the UI delegate method
/// `_webView:runBeforeUnloadConfirmPanelWithMessage:initiatedByFrame:completionHandler:` (see `BrowserTab`) for
/// navigations, and `-[WKWebView _tryClose]` for closing a tab. Both are used only when this WebKit has them
/// (approved 2026-12-04). Without them, tabs close and pages navigate without asking.
@MainActor
enum PageLeaving {
    private static let tryCloseSelector = NSSelectorFromString("_tryClose")

    static var canAskBeforeClosing: Bool { WKWebView.instancesRespond(to: tryCloseSelector) }

    /// Asks the page whether it may close. Returns true if it closed at once (no running page); otherwise WebKit runs
    /// the page's beforeunload, may show "Leave this page?", and calls `webViewDidClose` if the page may close.
    static func tryClose(_ webView: WKWebView) -> Bool {
        guard canAskBeforeClosing, let method = webView.method(for: tryCloseSelector) else { return true }
        typealias TryClose = @convention(c) (AnyObject, Selector) -> Bool
        return unsafeBitCast(method, to: TryClose.self)(webView, tryCloseSelector)
    }

    /// How long a page may take to answer before its tab closes anyway, so a stuck page never keeps a tab open.
    static let answerTimeout = Duration.seconds(2)
}

extension BrowserTab {
    /// WebKit's private beforeunload prompt. Page text is not shown, as browsers no longer show it.
    @objc(_webView:runBeforeUnloadConfirmPanelWithMessage:initiatedByFrame:completionHandler:)
    func webView(_ webView: WKWebView, runBeforeUnloadConfirmPanelWithMessage message: String,
                 initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping (Bool) -> Void) {
        isAskingToLeave = true
        let alert = NSAlert()
        alert.messageText = "Leave this page?"
        let host = frame.securityOrigin.host
        alert.informativeText = (host.isEmpty ? "" : "\(host): ") + "Changes you made may not be saved."
        alert.addButton(withTitle: "Stay")
        alert.addButton(withTitle: "Leave")
        Task { @MainActor in
            // The user is closing this tab: show it. A page leaving by itself waits like any other dialog.
            if isClosing { window?.select(self) }
            let response = await presentSheet(alert)
            let leave = response == .alertSecondButtonReturn || window == nil
            isAskingToLeave = false
            if !leave { answerClose(false) }
            completionHandler(leave)
        }
    }
}
