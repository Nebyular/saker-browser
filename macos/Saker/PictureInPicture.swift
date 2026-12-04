import AppKit
import WebKit

/// Picture in picture for website videos, in the system's floating window, with a way back to the tab.
///
/// The system WebKit enables picture in picture on macOS only through a private preference. Saker sets it only when
/// this WebKit has it (approved 2026-11-30); if a future macOS removes it, picture in picture is simply unavailable.
/// The floating window comes from the system's PIPAgent, which the sandbox reaches through a lookup exception for
/// that service alone (Saker.entitlements).
@MainActor
enum PictureInPicture {
    private static let setter = NSSelectorFromString("_setAllowsPictureInPictureMediaPlayback:")
    /// Scripts and messages live in their own content world, so websites cannot fake them.
    private static let world = WKContentWorld.world(name: "Saker picture in picture")
    private static let handlerName = "sakerPictureInPicture"

    /// Whether this WebKit lets Saker turn picture in picture on.
    static var isAvailable: Bool { WKPreferences.instancesRespond(to: setter) }

    static func enable(in configuration: WKWebViewConfiguration) {
        let preferences = configuration.preferences
        guard preferences.responds(to: setter), let method = preferences.method(for: setter) else { return }
        typealias Setter = @convention(c) (AnyObject, Selector, Bool) -> Void
        unsafeBitCast(method, to: Setter.self)(preferences, setter, true)

        // Tells Saker when a video enters or leaves picture in picture. A video still playing after it leaves came
        // back through the window's return button, so Saker shows its tab.
        let source = """
        document.addEventListener('enterpictureinpicture', () => {
            window.webkit.messageHandlers.\(handlerName).postMessage('enter');
        }, true);
        document.addEventListener('leavepictureinpicture', (event) => {
            const video = event.target;
            setTimeout(() => {
                window.webkit.messageHandlers.\(handlerName).postMessage(video.paused ? 'leave' : 'return');
            }, 0);
        }, true);
        """
        let controller = configuration.userContentController
        controller.addUserScript(WKUserScript(source: source, injectionTime: .atDocumentStart, forMainFrameOnly: false,
                                              in: world))
        controller.add(Messages(), contentWorld: world, name: handlerName)
    }

    /// One handler per configuration; it finds the tab from the web view that sent the message.
    private final class Messages: NSObject, WKScriptMessageHandler {
        func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
            guard let tab = (message.webView as? SakerWebView)?.tab, let body = message.body as? String else { return }
            switch body {
            case "enter": tab.isInPictureInPicture = true
            case "leave": tab.isInPictureInPicture = false
            case "return":
                tab.isInPictureInPicture = false
                tab.window?.select(tab)
                tab.window?.window?.makeKeyAndOrderFront(nil)
                NSApp.activate()
            default: break
            }
        }
    }
}
