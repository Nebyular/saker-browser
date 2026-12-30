import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

struct TabStripTests {
    @Test func arrowsShowOnlyWhereTabsAreHidden() {
        let start = TabStripOverflow(offset: 0, content: 1000, visible: 400)
        #expect(!start.before && start.after)
        #expect(start.target(forward: true) == 320)
        #expect(start.target(forward: false) == 0)
        let end = TabStripOverflow(offset: 600, content: 1000, visible: 400)
        #expect(end.before && !end.after)
        #expect(end.target(forward: true) == 600)
        let all = TabStripOverflow(offset: 0, content: 300, visible: 400)
        #expect(!all.before && !all.after)
        #expect(all.target(forward: true) == 0)
        // Tabs that fit once the arrows are gone need no arrows.
        let fits = TabStripOverflow(offset: 10, content: 440, visible: 400, arrows: 56)
        #expect(!fits.overflows && !fits.before && !fits.after)
    }

    @MainActor @Test func aDraggedTabLandsWhereTheLineShows() throws {
        let model = BrowserWindowModel(isPrivate: true)
        while model.tabs.count < 4 { model.newTab() }
        let tabs = model.tabs
        let drop = { (index: Int, after: Bool) in TabDrop.beside(tabs[index].id, after: after) }
        #expect(!model.canDrop(at: drop(2, true)))
        model.draggedTab = tabs[0].id
        // Beside itself nothing would move, so no line shows.
        #expect(!model.canDrop(at: drop(0, true)) && !model.canDrop(at: drop(1, false)))
        #expect(model.dropTab(at: drop(1, true)))
        #expect(model.tabs.map(\.id) == [1, 0, 2, 3].map { tabs[$0].id })
        model.draggedTab = tabs[3].id
        #expect(model.dropTab(at: drop(1, false)))
        #expect(model.tabs.map(\.id) == [3, 1, 0, 2].map { tabs[$0].id })
        // Pinned tabs keep to themselves.
        model.setPinned(tabs[2], true)
        model.draggedTab = tabs[3].id
        #expect(!model.canDrop(at: drop(2, false)))
        // Onto a group's name, and out again beside a loose tab.
        let group = model.newGroup(with: tabs[1])
        #expect(model.dropTab(at: .into(group.id)))
        #expect(tabs[3].groupID == group.id)
        model.draggedTab = tabs[3].id
        #expect(!model.canDrop(at: .into(group.id)))
        #expect(model.dropTab(at: drop(0, true)))
        #expect(tabs[3].groupID == nil)
    }
}

struct ToolbarExtrasTests {
    @Test func extensionsStartBehindTheirButton() throws {
        // Including for people who had unpinned some in an earlier version.
        let old = try JSONDecoder().decode(BrowserSettings.self, from: Data(#"{"unpinnedExtensions":["a"]}"#.utf8))
        #expect(old.pinnedExtensions.isEmpty)
        var changed = old
        changed.pinnedExtensions = ["b"]
        #expect(try JSONDecoder().decode(BrowserSettings.self, from: JSONEncoder().encode(changed)).pinnedExtensions == ["b"])
    }

    @Test func filesTakeOffFromThePointerOrTheMiddleOfThePage() {
        let page = CGRect(x: 100, y: 100, width: 800, height: 600)
        #expect(DownloadFlight.takeoff(pointer: CGPoint(x: 300, y: 200), page: page) == CGPoint(x: 300, y: 200))
        #expect(DownloadFlight.takeoff(pointer: CGPoint(x: 5, y: 5), page: page) == CGPoint(x: 500, y: 400))
    }
}

@MainActor struct WebViewHostTests {
    @Test func floatingVideosStayInTheWindowUnderTheSelectedTab() {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 400, height: 300), styleMask: [.titled], backing: .buffered, defer: true)
        let container = WebViewHost.Container(frame: NSRect(x: 0, y: 0, width: 400, height: 300))
        window.contentView = container
        let video = WKWebView(), other = WKWebView(), inspector = WKWebView()
        WebViewHost.arrange(video, over: [video], in: container)
        #expect(container.subviews == [video])
        window.makeFirstResponder(video)

        // Another tab: the video's page stays, below and without the keyboard.
        WebViewHost.arrange(other, over: [video], in: container)
        #expect(container.subviews == [video, other])
        #expect(video.isAccessibilityHidden() && !other.isAccessibilityHidden())
        #expect((window.firstResponder as? NSView)?.isDescendant(of: video) != true)

        // The video is back in its page: only the selected tab, and WebKit's own view beside it, are left.
        container.addSubview(inspector)
        WebViewHost.arrange(other, over: [], in: container)
        #expect(container.subviews == [other, inspector])

        // Back to the video's tab.
        WebViewHost.arrange(video, over: [], in: container)
        #expect(container.subviews == [video] && !video.isAccessibilityHidden())
    }
}
