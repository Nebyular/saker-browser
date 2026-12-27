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
    /// The script runs in its own content world, so the page cannot change the functions it uses. DOM events are shared
    /// between worlds, though, so a page can dispatch its own `enterpictureinpicture` and `leavepictureinpicture`: the
    /// script passes on only events WebKit itself fired (`isTrusted`) at a video.
    private static let world = WKContentWorld.world(name: "Saker picture in picture")
    private static let handlerName = "sakerPictureInPicture"

    /// Whether this WebKit lets Saker turn picture in picture on.
    static var isAvailable: Bool { WKPreferences.instancesRespond(to: setter) }

    /// Saker's script for these events, run in `world` in every frame (internal for tests).
    static let eventScript = """
    (() => {
        const real = (event) => event.isTrusted && event.target instanceof HTMLVideoElement;
        document.addEventListener('enterpictureinpicture', (event) => {
            if (!real(event)) return;
            window.webkit.messageHandlers.\(handlerName).postMessage('enter');
        }, true);
        document.addEventListener('leavepictureinpicture', (event) => {
            if (!real(event)) return;
            const video = event.target;
            setTimeout(() => {
                window.webkit.messageHandlers.\(handlerName).postMessage(video.paused ? 'leave' : 'return');
            }, 0);
        }, true);
    })();
    """

    static func enable(in configuration: WKWebViewConfiguration) {
        watchClicks()
        let preferences = configuration.preferences
        guard preferences.responds(to: setter), let method = preferences.method(for: setter) else { return }
        typealias Setter = @convention(c) (AnyObject, Selector, Bool) -> Void
        unsafeBitCast(method, to: Setter.self)(preferences, setter, true)

        // Tells Saker when a video enters or leaves picture in picture. A video still playing after it leaves came
        // back through the window's return button, so Saker shows its tab. Subframes report too (an embedded video
        // in picture in picture keeps its tab awake), but only the main frame's return brings the tab forward.
        let controller = configuration.userContentController
        controller.addUserScript(WKUserScript(source: eventScript, injectionTime: .atDocumentStart, forMainFrameOnly: false,
                                              in: world))
        controller.add(Messages(), contentWorld: world, name: handlerName)
    }

    /// When a click in one of Saker's own windows last ended.
    private static var lastOwnClick = Date.distantPast
    private static var clickMonitor: Any?

    private static func watchClicks() {
        guard clickMonitor == nil else { return }
        clickMonitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .leftMouseUp]) { event in
            lastOwnClick = Date()
            return event
        }
    }

    /// Whether the last click, `ago` seconds back, was on the floating window's button: recent, and not in Saker, such
    /// as on another tab.
    static func isReturnClick(ago: TimeInterval, ownClickAgo: TimeInterval) -> Bool { ago < 1.5 && ownClickAgo > ago + 0.25 }

    /// What a message from the page does to a tab.
    enum Action: Equatable {
        case none
        /// Just the tab's picture-in-picture state.
        case setState(Bool)
        /// Leaves picture in picture and brings the tab forward.
        case returnToTab
    }

    /// The tab is brought forward only for a return from the main frame, after WebKit reported the tab entering picture
    /// in picture, and only once per entry: never on a message alone.
    static func action(for body: String, isMainFrame: Bool, wasInPictureInPicture: Bool) -> Action {
        switch body {
        case "enter": .setState(true)
        case "leave": .setState(false)
        case "return": isMainFrame && wasInPictureInPicture ? .returnToTab : .setState(false)
        default: .none
        }
    }

    /// One handler per configuration; it finds the tab from the web view that sent the message.
    private final class Messages: NSObject, WKScriptMessageHandler {
        func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
            guard let tab = (message.webView as? SakerWebView)?.tab, let body = message.body as? String else { return }
            switch PictureInPicture.action(for: body, isMainFrame: message.frameInfo.isMainFrame,
                                           wasInPictureInPicture: tab.isInPictureInPicture) {
            case .none: break
            case .setState(let active): tab.isInPictureInPicture = active
            case .returnToTab:
                tab.isInPictureInPicture = false
                // The floating window's return button is a click, in another process; a page leaving by script comes
                // with none, and doesn't get to bring itself forward.
                guard PictureInPicture.isReturnClick(ago: CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: .leftMouseUp),
                                                     ownClickAgo: Date().timeIntervalSince(PictureInPicture.lastOwnClick)) else { break }
                tab.window?.select(tab)
                tab.window?.window?.makeKeyAndOrderFront(nil)
                NSApp.activate()
            }
        }
    }
}
