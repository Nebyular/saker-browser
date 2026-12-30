import AppKit
import WebKit

/// Back from a new tab's first page closes the tab and goes to the tab it was opened from, as in Safari; Forward straight
/// after brings it back.
struct TabReturn: Equatable {
    /// The tab Back led to, where Forward reopens the closed one.
    let tab: BrowserTab.ID
}

extension BrowserWindowModel {
    /// The tab Back leads to by closing `tab`: only from its first page, and while that tab is still in this window. A start
    /// page has nothing to go back from, and a pinned tab stays.
    func returnTab(of tab: BrowserTab) -> BrowserTab? {
        guard !tab.canGoBack, !tab.isPinned, !tab.displayAddress.isEmpty, let from = tab.cameFrom, from !== tab,
              tabs.contains(where: { $0 === from }) else { return nil }
        return from
    }

    /// Whether Forward reopens the tab Back just closed. Anything done since, such as opening another page or tab, ends that.
    var forwardReopensTab: Bool { tabReturn != nil && tabReturn?.tab == selectedTabID && !closedTabs.isEmpty }

    var canGoBack: Bool { selectedTab.map { $0.canGoBack || returnTab(of: $0) != nil } ?? false }
    var canGoForward: Bool { forwardReopensTab || selectedTab?.canGoForward == true }

    func goBack() {
        guard let tab = selectedTab else { return }
        guard let from = returnTab(of: tab) else { tab.goBack(); return }
        Task {
            // The page may ask to stay, for unsaved changes.
            let kept = tab.sessionTab() != nil
            guard await askToClose(tab), tabs.contains(where: { $0 === from }) else { return }
            select(from)
            guard kept else { return }
            tabReturn = TabReturn(tab: from.id)
            // WebKit's own swipe would go forward in this page instead.
            from.webView.allowsBackForwardNavigationGestures = false
        }
    }

    func goForward() {
        guard forwardReopensTab, let from = selectedTab else { selectedTab?.goForward(); return }
        reopenClosedTab()
        selectedTab?.cameFrom = from
    }

    func forgetReturn() {
        guard let tabReturn else { return }
        self.tabReturn = nil
        tabs.first { $0.id == tabReturn.tab }?.webView.allowsBackForwardNavigationGestures = true
    }
}

/// The two-finger swipe where WebKit has no page to go to in the tab itself, so that it matches the Back and Forward buttons.
/// WebKit handles every other swipe.
@MainActor
final class TabSwipe {
    private var across: CGFloat = 0, down: CGFloat = 0
    private var isTracking = false

    /// How far the fingers go, and how much straighter than up or down.
    nonisolated static let distance: CGFloat = 90
    enum Direction { case back, forward }
    nonisolated static func direction(across: CGFloat, down: CGFloat) -> Direction? {
        guard abs(across) >= distance, abs(across) > 2 * abs(down) else { return nil }
        return across > 0 ? .back : .forward
    }

    /// Runs in Saker's own content world when a swipe starts, so pages have no listener otherwise. A swipe the page used itself,
    /// for a map or something that scrolls sideways, isn't ours. One over an embedded frame isn't seen, so it does nothing.
    static let watchScript = """
    globalThis.sakerSwipe?.abort();
    globalThis.sakerSwipe = new AbortController();
    globalThis.sakerSwipeSeen = false; globalThis.sakerSwipeUsed = false;
    window.addEventListener('wheel', (event) => {
        if (!event.isTrusted) return;
        sakerSwipeSeen = true;
        if (event.defaultPrevented) sakerSwipeUsed = true;
        if (Math.abs(event.deltaX) <= Math.abs(event.deltaY)) return;
        for (const element of event.composedPath()) {
            if (!(element instanceof Element) || element.scrollWidth <= element.clientWidth) continue;
            const root = element === document.scrollingElement;
            if (!root && !['auto', 'scroll'].includes(getComputedStyle(element).overflowX)) continue;
            const left = Math.abs(element.scrollLeft), room = element.scrollWidth - element.clientWidth;
            if (event.deltaX < 0 ? left > 1 : left < room - 1) sakerSwipeUsed = true;
        }
    }, { passive: true, signal: sakerSwipe.signal });
    """
    static let resultScript = "globalThis.sakerSwipe?.abort(); globalThis.sakerSwipeSeen === true && globalThis.sakerSwipeUsed === false"
    static let world = WKContentWorld.world(name: "Saker swipe")

    func scrolled(_ event: NSEvent, in webView: SakerWebView) {
        if event.phase == .began {
            across = 0
            down = 0
            guard NSEvent.isSwipeTrackingFromScrollEventsEnabled, let tab = webView.tab, let window = tab.window, window.selectedTab === tab,
                  window.returnTab(of: tab) != nil || window.forwardReopensTab else { isTracking = false; return }
            isTracking = true
            webView.evaluateJavaScript(Self.watchScript + "; 0", in: nil, in: Self.world)
        }
        guard isTracking else { return }
        across += event.scrollingDeltaX
        down += event.scrollingDeltaY
        guard event.phase == .ended || event.phase == .cancelled else { return }
        isTracking = false
        guard event.phase == .ended, let direction = Self.direction(across: across, down: down) else { return }
        webView.evaluateJavaScript(Self.resultScript, in: nil, in: Self.world) { [weak webView] result in
            guard case .success(let free) = result, free as? Bool == true, let tab = webView?.tab, let window = tab.window,
                  window.selectedTab === tab else { return }
            switch direction {
            case .back: window.goBack()
            case .forward: window.goForward()
            }
        }
    }
}
