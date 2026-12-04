import AppKit
import SwiftUI
import WebKit

/// Shows the selected tab's WKWebView. Switching tabs swaps the web view inside one container.
struct WebViewHost: NSViewRepresentable {
    let webView: WKWebView

    func makeNSView(context: Context) -> NSView {
        let container = NSView()
        install(webView, in: container)
        return container
    }

    func updateNSView(_ container: NSView, context: Context) {
        if container.subviews.first !== webView { install(webView, in: container) }
    }

    private func install(_ webView: WKWebView, in container: NSView) {
        container.subviews.forEach { $0.removeFromSuperview() }
        webView.frame = container.bounds
        webView.autoresizingMask = [.width, .height]
        container.addSubview(webView)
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
