import AppKit
import WebKit

/// Saker's windows as extensions see them (browser.windows).
extension BrowserWindowModel: WKWebExtensionWindow {
    func tabs(for context: WKWebExtensionContext) -> [any WKWebExtensionTab] { tabs }

    func activeTab(for context: WKWebExtensionContext) -> (any WKWebExtensionTab)? { selectedTab }

    func windowType(for context: WKWebExtensionContext) -> WKWebExtension.WindowType { .normal }

    func windowState(for context: WKWebExtensionContext) -> WKWebExtension.WindowState {
        guard let window else { return .normal }
        if window.isMiniaturized { return .minimized }
        if window.styleMask.contains(.fullScreen) { return .fullscreen }
        return .normal
    }

    func isPrivate(for context: WKWebExtensionContext) -> Bool { isPrivate }

    func frame(for context: WKWebExtensionContext) -> CGRect { window?.frame ?? .null }

    func screenFrame(for context: WKWebExtensionContext) -> CGRect { window?.screen?.frame ?? .null }

    func focus(for context: WKWebExtensionContext) async throws {
        window?.makeKeyAndOrderFront(nil)
        NSApp.activate()
    }

    func close(for context: WKWebExtensionContext) async throws {
        window?.performClose(nil)
    }
}

/// Saker's tabs as extensions see them (browser.tabs).
extension BrowserTab: WKWebExtensionTab {
    func window(for context: WKWebExtensionContext) -> (any WKWebExtensionWindow)? { window }

    func indexInWindow(for context: WKWebExtensionContext) -> Int {
        window?.tabs.firstIndex { $0 === self } ?? NSNotFound
    }

    func parentTab(for context: WKWebExtensionContext) -> (any WKWebExtensionTab)? { opener }

    func webView(for context: WKWebExtensionContext) -> WKWebView? { webView }

    func title(for context: WKWebExtensionContext) -> String? { displayTitle }

    func isPinned(for context: WKWebExtensionContext) -> Bool { isPinned }

    func setPinned(_ pinned: Bool, for context: WKWebExtensionContext) async throws {
        window?.setPinned(self, pinned)
    }

    func zoomFactor(for context: WKWebExtensionContext) -> Double { zoom }

    func isMuted(for context: WKWebExtensionContext) -> Bool { isMuted }

    func setMuted(_ muted: Bool, for context: WKWebExtensionContext) async throws {
        guard TabAudio.isAvailable else { throw CocoaError(.featureUnsupported) }
        setMuted(muted)
    }

    func isPlayingAudio(for context: WKWebExtensionContext) -> Bool { isPlayingAudio }

    func url(for context: WKWebExtensionContext) -> URL? { url }

    func isLoadingComplete(for context: WKWebExtensionContext) -> Bool { !isLoading }

    func loadURL(_ url: URL, for context: WKWebExtensionContext) async throws {
        giveUpSavedPage()
        webView.load(URLRequest(url: url))
    }

    func reload(fromOrigin: Bool, for context: WKWebExtensionContext) async throws {
        if fromOrigin { webView.reloadFromOrigin() } else { reload() }
    }

    func goBack(for context: WKWebExtensionContext) async throws { goBack() }

    func goForward(for context: WKWebExtensionContext) async throws { goForward() }

    func activate(for context: WKWebExtensionContext) async throws {
        window?.select(self)
        window?.window?.makeKeyAndOrderFront(nil)
    }

    func isSelected(for context: WKWebExtensionContext) -> Bool { window?.selectedTabID == id }

    func close(for context: WKWebExtensionContext) async throws {
        window?.close(self)
    }
}
