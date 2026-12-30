import AppKit
import SwiftUI
import WebKit

/// Shows the selected tab's WKWebView. Switching tabs swaps the web view inside one container.
///
/// Tabs with a video in picture in picture stay in the container, underneath: WebKit doesn't finish the floating
/// window's return button for a page that is in no window, so the video would stay out and its tab never come forward.
struct WebViewHost: NSViewRepresentable {
    let webView: WKWebView
    var underneath: [WKWebView] = []

    /// Remembers which tab's page is on top; WebKit adds views of its own beside it, such as a docked Web Inspector.
    final class Container: NSView {
        weak var top: WKWebView?
        var underneath: [WKWebView] = []
    }

    func makeNSView(context: Context) -> Container {
        let container = Container()
        Self.arrange(webView, over: underneath, in: container)
        return container
    }

    func updateNSView(_ container: Container, context: Context) {
        Self.arrange(webView, over: underneath, in: container)
    }

    /// Internal for tests.
    static func arrange(_ webView: WKWebView, over underneath: [WKWebView], in container: Container) {
        let underneath = underneath.filter { $0 !== webView }
        let changesTab = container.top !== webView || webView.superview !== container
        for view in changesTab ? container.subviews : container.underneath
        where view !== webView && view.superview === container && !underneath.contains(where: { $0 === view }) {
            view.removeFromSuperview()
        }
        for view in underneath {
            // Out of sight, so it must not keep the keyboard.
            if let window = view.window, let focused = window.firstResponder as? NSView, focused.isDescendant(of: view) {
                window.makeFirstResponder(nil)
            }
            view.setAccessibilityHidden(true)
            if view.superview !== container { add(view, to: container, at: .below) }
        }
        webView.setAccessibilityHidden(false)
        if changesTab { add(webView, to: container, at: .above) }
        container.top = webView
        container.underneath = underneath
    }

    private static func add(_ webView: WKWebView, to container: NSView, at place: NSWindow.OrderingMode) {
        webView.frame = container.bounds
        webView.autoresizingMask = [.width, .height]
        container.addSubview(webView, positioned: place, relativeTo: nil)
    }
}

/// Hands the hosting NSWindow to the model, for closing the window and key handling.
struct WindowAccessor: NSViewRepresentable {
    let model: BrowserWindowModel

    func makeNSView(context: Context) -> WindowReportingView {
        let view = WindowReportingView()
        view.model = model
        return view
    }

    func updateNSView(_ view: WindowReportingView, context: Context) {
        view.model = model
        view.report()
    }
}

/// Tells its model about the window as soon as it joins one, so every window takes part in the session and
/// keyboard handling, however SwiftUI orders its updates.
final class WindowReportingView: NSView {
    weak var model: BrowserWindowModel?

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        report()
    }

    func report() {
        if let window, let model, model.window !== window { model.window = window }
    }
}
