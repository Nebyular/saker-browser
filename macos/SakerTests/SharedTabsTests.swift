import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// Pinned and grouped tabs in real windows, as Saker Sync keeps them in step (spec 5.12).
@MainActor @Suite(.serialized) struct SharedTabsTests {
    private func window(_ tabs: [SessionSnapshot.Tab], selected: Int = 0) -> BrowserWindowModel {
        let model = BrowserWindowModel(restoring: .init(selected: selected, tabs: tabs))
        let window = NSWindow(contentRect: .init(x: 0, y: 0, width: 400, height: 300), styleMask: [.titled, .closable], backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        // The model holds its window weakly.
        Self.held.append(window)
        model.window = window
        return model
    }
    private static var held: [NSWindow] = []
    private func plain(_ name: String) -> SessionSnapshot.Tab { .init(url: "https://\(name).test/", title: name) }
    private func pin(_ name: String, _ id: UUID = UUID()) -> SharedTabsData.Tab {
        .init(id: id, title: name, url: "https://\(name).test/", pinned: true)
    }
    private func names(_ model: BrowserWindowModel) -> [String] { model.tabs.map(\.title) }
    private func pinned(_ model: BrowserWindowModel) -> Int { model.tabs.count { $0.isPinned } }
    private func closed(_ model: BrowserWindowModel) -> Bool { !BrowserWindowModel.orderedOpenWindows().contains { $0 === model } }
    private func settled(_ condition: () -> Bool) async {
        for _ in 0..<500 where !condition() { try? await Task.sleep(for: .milliseconds(20)) }
    }
    private func finish(_ models: BrowserWindowModel...) {
        SharedTabs.shared.stop()
        SharedTabs.shared.deleted = { _ in nil }
        for model in models { model.window?.close() }
        Self.held = []
    }

    @Test func tabsAppearChangeAndCloseInTheOpenWindow() async {
        let model = window([plain("a")])
        let one = pin("one"), two = pin("two"), group = SharedTabsData.Group(id: UUID(), name: "Trip", colour: "#1a73e8")
        let grouped = SharedTabsData.Tab(id: UUID(), title: "g", url: "https://g.test/", pinned: false, group: group.id)
        SharedTabs.shared.start(SharedTabsData())
        defer { finish(model) }
        SharedTabs.shared.apply(.init(groups: [group], tabs: [one, two, grouped]), closed: [])
        #expect(names(model) == ["one", "two", "a", "g"] || names(model) == ["one", "two", "g", "a"])
        #expect(model.groups.map(\.name) == ["Trip"] && model.selectedTab?.title == "a")
        // Nothing is loaded until it is selected.
        #expect(!model.tabs.contains { $0.sharedID != nil && !$0.isAsleep })
        // Closed elsewhere: closed here. Unpinned elsewhere: stays, as an ordinary tab.
        SharedTabs.shared.apply(.init(groups: [], tabs: []), closed: [one.id, grouped.id])
        await settled { model.tabs.count == 2 }
        #expect(Set(names(model)) == ["two", "a"] && pinned(model) == 0 && model.groups.isEmpty, "\(names(model))")
    }

    @Test func aTabClosedElsewhereDoesntComeBackFromAnOldSession() async {
        let gone = UUID(), new = UUID()
        var old = plain("gone"), other = plain("new")
        (old.pinned, old.shared) = (true, gone)
        (other.pinned, other.shared) = (true, new)
        let model = window([old, other, plain("a")], selected: 2)
        SharedTabs.shared.deleted = { $0 == gone ? false : nil }
        SharedTabs.shared.start(SharedTabsData())
        defer { finish(model) }
        await settled { model.tabs.count == 2 }
        #expect(!names(model).contains("gone"))
        #expect(SharedTabs.shared.data?.tabs.map(\.title) == ["new"])
    }

    @Test func closingAWindowTwiceKeepsItsSharedTabs() async {
        let model = window([plain("a")]), other = window([plain("b")])
        let one = pin("one")
        SharedTabs.shared.start(SharedTabsData())
        defer { finish(model, other) }
        BrowserWindowModel.lastActive = model
        SharedTabs.shared.apply(.init(tabs: [one, pin("two")]), closed: [])
        #expect(pinned(model) == 2)
        model.requestCloseWindow()
        model.requestCloseWindow()
        // They move to another window that is open (the test app has one of its own).
        func moved() -> Int { BrowserWindowModel.orderedOpenWindows().reduce(0) { $0 + pinned($1) } }
        await settled { closed(model) && moved() == 2 }
        #expect(closed(model) && moved() == 2)
        #expect(SharedTabs.shared.data?.tabs.count == 2)
    }

    @Test(arguments: [
        ("<input><textarea>x</textarea><select><option>a<option>b</select><div contenteditable></div>", "", false),
        ("<select id=s><option>a<option>b</select>", "s.selectedIndex = 1", true),
        ("<select id=s><option>a<option selected>b</select>", "s.selectedIndex = 0", true),
        ("<div id=e contenteditable></div><input>", "e.textContent = 'draft'", true),
        ("<input id=i>", "i.value = 'x'", true),
        ("<input id=c type=checkbox checked>", "c.checked = false", true),
        ("<div id=h></div>", "h.attachShadow({mode: 'open'}).innerHTML = '<input>'; h.shadowRoot.firstChild.value = 'x'", true),
    ])
    func unsavedInputIsNoticed(html: String, change: String, expected: Bool) async throws {
        let view = WKWebView(frame: .init(x: 0, y: 0, width: 200, height: 200))
        view.loadHTMLString("<!doctype html><title>ready</title>" + html, baseURL: URL(string: "https://example.com/"))
        await settled { view.title == "ready" && !view.isLoading }
        _ = try await view.callAsyncJavaScript(change.isEmpty ? "return 1" : change + "; return 1", contentWorld: .page)
        #expect(try await view.callAsyncJavaScript(FrameInput.unsaved, contentWorld: .defaultClient) as? Bool == expected)
    }
}
