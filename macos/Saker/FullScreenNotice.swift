import AppKit
import WebKit

/// Says which site filled the screen, and how to leave, when a page goes full screen: a page could otherwise draw a
/// browser window with another site's address. It shows again when typing starts after a pause.
@MainActor
final class FullScreenNotice {
    private weak var tab: BrowserTab?
    private var observation: NSKeyValueObservation?
    private var keys: Any?
    private var panel: NSPanel?
    private var hiding: Task<Void, Never>?
    private var lastKey = Date.distantPast
    static let shownFor = Duration.seconds(4)
    static let typingPause: TimeInterval = 10

    init(_ tab: BrowserTab) {
        self.tab = tab
        observation = tab.webView.observe(\.fullscreenState) { [weak self] webView, _ in
            MainActor.assumeIsolated { self?.changed(webView) }
        }
    }

    isolated deinit { end() }

    static func text(host: String?) -> String {
        (host.flatMap { $0.isEmpty ? nil : $0 } ?? "This page") + " is full screen. Press Esc to leave."
    }

    private func changed(_ webView: WKWebView) {
        switch webView.fullscreenState {
        case .inFullscreen:
            lastKey = .distantPast
            show()
            if keys == nil {
                keys = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                    MainActor.assumeIsolated { self?.typed(event) }
                    return event
                }
            }
        case .exitingFullscreen, .notInFullscreen: end()
        default: break
        }
    }

    private func typed(_ event: NSEvent) {
        guard let window = tab?.webView.window, event.window === window else { return }
        if Date().timeIntervalSince(lastKey) > Self.typingPause { show() }
        lastKey = Date()
    }

    private func show() {
        // While a page is full screen, its web view is in WebKit's own full-screen window.
        guard let tab, let window = tab.webView.window else { return }
        let panel = panel ?? makePanel()
        self.panel = panel
        let host = tab.url?.host()
        let label = NSTextField(labelWithString: Self.text(host: host))
        label.font = .systemFont(ofSize: 17, weight: .semibold)
        label.textColor = .white
        // A long host keeps its end, the site's own domain.
        label.lineBreakMode = .byTruncatingHead
        let size = NSSize(width: min(label.fittingSize.width + 48, window.frame.width - 40), height: 52)
        label.frame = NSRect(x: 24, y: (size.height - label.fittingSize.height) / 2, width: size.width - 48, height: label.fittingSize.height)
        let back = NSView(frame: NSRect(origin: .zero, size: size))
        back.wantsLayer = true
        back.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.85).cgColor
        back.layer?.borderColor = NSColor.white.withAlphaComponent(0.5).cgColor
        back.layer?.borderWidth = 1
        back.layer?.cornerRadius = 12
        back.addSubview(label)
        panel.contentView = back
        panel.setFrame(NSRect(x: window.frame.midX - size.width / 2, y: window.frame.maxY - size.height - 60, width: size.width, height: size.height),
                       display: true)
        if panel.parent !== window { window.addChildWindow(panel, ordered: .above) }
        panel.orderFront(nil)
        NSAccessibility.post(element: panel, notification: .announcementRequested,
                             userInfo: [.announcement: Self.text(host: host), .priority: NSAccessibilityPriorityLevel.high.rawValue])
        hiding?.cancel()
        hiding = Task { [weak self] in
            try? await Task.sleep(for: Self.shownFor)
            if !Task.isCancelled { self?.hide() }
        }
    }

    private func makePanel() -> NSPanel {
        let panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.ignoresMouseEvents = true
        panel.isReleasedWhenClosed = false
        panel.collectionBehavior = [.fullScreenAuxiliary]
        return panel
    }

    private func hide() {
        guard let panel else { return }
        panel.parent?.removeChildWindow(panel)
        panel.orderOut(nil)
    }

    private func end() {
        hiding?.cancel()
        hide()
        if let keys { NSEvent.removeMonitor(keys) }
        keys = nil
    }
}
