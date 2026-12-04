import AppKit
import WebKit

/// Tab sound: whether a page is playing audio, and muting it, as on Windows.
///
/// The system WebKit offers neither publicly on macOS, so Saker uses WebKit's own page mute and audio state
/// (`_setPageMuted:`, `_mediaMutedState`, `_isPlayingAudio`), only when this WebKit has them (approved 2026-11-30).
/// If a future macOS removes them, tabs simply show no sound indicator and Mute Tab is unavailable.
@MainActor
enum TabAudio {
    private static let setMuted = NSSelectorFromString("_setPageMuted:")
    private static let mutedState = NSSelectorFromString("_mediaMutedState")
    private static let playingAudio = NSSelectorFromString("_isPlayingAudio")
    /// WebKit's `_WKMediaAudioMuted` bit; the other bits (capture devices) are left as they are.
    private static let audioMutedBit: UInt = 1

    static var isAvailable: Bool {
        WKWebView.instancesRespond(to: setMuted) && WKWebView.instancesRespond(to: mutedState)
    }

    static var canObservePlaying: Bool { WKWebView.instancesRespond(to: playingAudio) }

    static func setMuted(_ muted: Bool, in webView: WKWebView) {
        guard isAvailable, let getter = webView.method(for: mutedState), let setter = webView.method(for: setMuted) else { return }
        typealias Getter = @convention(c) (AnyObject, Selector) -> UInt
        typealias Setter = @convention(c) (AnyObject, Selector, UInt) -> Void
        let current = unsafeBitCast(getter, to: Getter.self)(webView, mutedState)
        let next = muted ? current | audioMutedBit : current & ~audioMutedBit
        if next != current { unsafeBitCast(setter, to: Setter.self)(webView, setMuted, next) }
    }

    static func isPlayingAudio(_ webView: WKWebView) -> Bool {
        guard canObservePlaying, let getter = webView.method(for: playingAudio) else { return false }
        typealias Getter = @convention(c) (AnyObject, Selector) -> Bool
        return unsafeBitCast(getter, to: Getter.self)(webView, playingAudio)
    }

    /// Calls `changed` whenever the page starts or stops playing audio, until the returned observer is released.
    static func observePlaying(_ webView: WKWebView, changed: @escaping @MainActor () -> Void) -> AnyObject? {
        guard canObservePlaying else { return nil }
        return PlayingObserver(webView, changed)
    }
}

/// Key-value observation of WebKit's `_isPlayingAudio`, which has no Swift key path.
private final class PlayingObserver: NSObject {
    private weak var webView: WKWebView?
    private let changed: @MainActor () -> Void
    private static let key = "_isPlayingAudio"

    init(_ webView: WKWebView, _ changed: @escaping @MainActor () -> Void) {
        self.webView = webView
        self.changed = changed
        super.init()
        webView.addObserver(self, forKeyPath: Self.key, options: [], context: nil)
    }

    deinit { webView?.removeObserver(self, forKeyPath: Self.key) }

    override func observeValue(forKeyPath keyPath: String?, of object: Any?, change: [NSKeyValueChangeKey: Any]?,
                               context: UnsafeMutableRawPointer?) {
        let changed = self.changed
        if Thread.isMainThread { MainActor.assumeIsolated { changed() } } else { Task { @MainActor in changed() } }
    }
}
