import AppKit
import WebKit

/// Picture in picture for website videos, in the system's floating window, with a way back to the tab. The address bar
/// shows a button for it while the page has a video that can use it.
///
/// The system WebKit enables picture in picture on macOS only through a private preference. Saker sets it only when
/// this WebKit has it (approved 2026-11-30); if a future macOS removes it, picture in picture is simply unavailable.
/// The floating window comes from the system's PIPAgent, which the sandbox reaches through a lookup exception for
/// that service alone (Saker.entitlements).
@MainActor
enum PictureInPicture {
    private static let setter = NSSelectorFromString("_setAllowsPictureInPictureMediaPlayback:")
    /// The script runs in its own content world, so the page cannot change the functions it uses. DOM events are shared
    /// between worlds, though, so a page can dispatch its own: the script passes on only events WebKit itself fired
    /// (`isTrusted`) at a video, and reads the video's real mode. WebKit doesn't mark its `enterpictureinpicture` and
    /// `leavepictureinpicture` as trusted, so they can't be told from a page's; `webkitpresentationmodechanged` can.
    private static let world = WKContentWorld.world(name: "Saker picture in picture")
    private static let handlerName = "sakerPictureInPicture"

    /// Whether this WebKit lets Saker turn picture in picture on.
    static var isAvailable: Bool { WKPreferences.instancesRespond(to: setter) }

    /// Saker's script for these events, run in `world` in every frame (internal for tests).
    static let eventScript = """
    (() => {
        let floating = null;
        document.addEventListener('webkitpresentationmodechanged', (event) => {
            const video = event.target;
            if (!event.isTrusted || !(video instanceof HTMLVideoElement)) return;
            if (video.webkitPresentationMode === 'picture-in-picture') {
                floating = video;
                window.webkit.messageHandlers.\(handlerName).postMessage('enter');
            } else if (video === floating) {
                floating = null;
                setTimeout(() => {
                    window.webkit.messageHandlers.\(handlerName).postMessage(video.paused ? 'leave' : 'return');
                }, 0);
            }
        }, true);

        // Whether this frame has a video for Saker's button: loaded, allowed by the page, and not a tiny one.
        const usable = (video) => {
            const box = video.getBoundingClientRect();
            return video.isConnected && video.readyState > 0 && video.videoWidth > 0 && box.width >= 200 && box.height >= 110
                && !video.disablePictureInPicture && video.webkitSupportsPresentationMode('picture-in-picture');
        };
        // The playing one first, then the largest.
        const best = () => [...document.querySelectorAll('video')].filter(usable).sort((a, b) =>
            (a.paused - b.paused) || (b.clientWidth * b.clientHeight - a.clientWidth * a.clientHeight))[0];
        let available = false, timer = 0, checked = 0;
        const tell = (now) => {
            if (now === available) return;
            available = now;
            window.webkit.messageHandlers.\(handlerName).postMessage(now ? 'available' : 'unavailable');
            // A video taken out of the page fires nothing, so while there is one, look again now and then.
            clearInterval(timer);
            if (now) timer = setInterval(() => { if (!document.hidden) check(); }, 3000);
        };
        const check = () => { checked = Date.now(); tell(!!best()); };
        for (const name of ['loadedmetadata', 'playing', 'emptied', 'resize']) {
            document.addEventListener(name, (event) => { if (event.target instanceof HTMLVideoElement) check(); }, true);
        }
        // Catches a playing video that was too small or hidden before.
        document.addEventListener('timeupdate', () => { if (!available && Date.now() - checked > 2000) check(); }, true);
        window.addEventListener('pagehide', () => tell(false));
        window.addEventListener('pageshow', (event) => { if (event.persisted) check(); });

        // Saker's button. True if a video entered or left picture in picture.
        globalThis.sakerTogglePictureInPicture = () => {
            const shown = [...document.querySelectorAll('video')].find((video) => video.webkitPresentationMode === 'picture-in-picture');
            const video = shown ?? best();
            if (!video) { check(); return false; }
            video.webkitSetPresentationMode(shown ? 'inline' : 'picture-in-picture');
            return true;
        };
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

    /// Whether the last click was on the floating window's button: up to 1.5 seconds before the video came back, not
    /// after it, and not in Saker, such as on another tab. `ago` and `ownClickAgo` count back from that moment.
    static func isReturnClick(ago: TimeInterval, ownClickAgo: TimeInterval) -> Bool {
        ago > -0.05 && ago < 1.5 && ownClickAgo > ago + 0.25
    }

    /// Checks the last click. The system's count can be half a second behind, and a video can be back sooner than that.
    private static func cameFromReturnButton() async -> Bool {
        let returned = Date()
        for wait in [0, 200, 200, 200] {
            try? await Task.sleep(for: .milliseconds(wait))
            let since = Date().timeIntervalSince(returned)
            // The press counts too: the video can be back before the button is let go.
            let click = min(CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: .leftMouseDown),
                            CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: .leftMouseUp))
            if isReturnClick(ago: click - since, ownClickAgo: returned.timeIntervalSince(lastOwnClick)) { return true }
        }
        return false
    }

    /// Saker's button: opens the page's video in the floating window, or puts it back.
    static func toggle(in tab: BrowserTab) {
        guard let frame = tab.pictureInPictureFrame else { return }
        // Saker's own click, so this counts as the user's action in the page.
        tab.webView.evaluateJavaScript("sakerTogglePictureInPicture()", in: frame, in: world) { [weak tab] result in
            if case .success(let done) = result, done as? Bool == true { return }
            tab?.forgetPictureInPicture(frame)
            tab?.statusMessage = "This video is no longer available for picture in picture."
        }
    }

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
            switch body {
            case "available": tab.offerPictureInPicture(message.frameInfo); return
            case "unavailable": tab.forgetPictureInPicture(message.frameInfo); return
            // The frame with the floating video is the one the button puts back.
            case "enter": tab.offerPictureInPicture(message.frameInfo)
            default: break
            }
            switch PictureInPicture.action(for: body, isMainFrame: message.frameInfo.isMainFrame,
                                           wasInPictureInPicture: tab.isInPictureInPicture) {
            case .none: break
            case .setState(let active): tab.isInPictureInPicture = active
            case .returnToTab:
                tab.isInPictureInPicture = false
                // The floating window's return button is a click, in another process; a page leaving by script comes
                // with none, and doesn't get to bring itself forward.
                Task { [weak tab] in
                    guard await PictureInPicture.cameFromReturnButton(), let tab, let window = tab.window else { return }
                    window.select(tab)
                    window.window?.makeKeyAndOrderFront(nil)
                    NSApp.activate()
                }
            }
        }
    }
}
