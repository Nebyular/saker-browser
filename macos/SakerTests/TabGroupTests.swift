import Foundation
import Testing
@testable import Saker

@MainActor @Suite(.serialized) struct TabGroupTests {
    /// A window model with sleeping tabs named by letter; nothing is loaded but the selected one.
    private func window(_ names: String, selected: Int = 0) -> BrowserWindowModel {
        BrowserWindowModel(restoring: .init(selected: selected, tabs: names.map { .init(url: "https://\($0).test/", title: String($0)) }))
    }
    private func order(_ model: BrowserWindowModel) -> String { model.tabs.map(\.title).joined() }
    private func tab(_ model: BrowserWindowModel, _ name: String) -> BrowserTab { model.tabs.first { $0.title == name }! }

    @Test func groupedTabsStayTogether() {
        let model = window("abcde")
        let group = model.newGroup(with: tab(model, "b"))
        model.add(tab(model, "e"), to: group.id)
        #expect(order(model) == "abecd")
        model.setPinned(tab(model, "d"), true)
        #expect(order(model) == "dabec")
        // Pinning takes a tab out of its group.
        model.setPinned(tab(model, "b"), true)
        #expect(order(model) == "dbaec")
        #expect(model.tabs(in: group.id).map(\.title) == ["e"])
        // Dragging onto a grouped tab joins the group, onto another leaves it.
        model.move(tab(model, "a").id, beside: tab(model, "e"), after: true)
        #expect(model.tabs(in: group.id).count == 2)
        model.move(tab(model, "a").id, beside: tab(model, "c"), after: false)
        #expect(model.tabs(in: group.id).map(\.title) == ["e"])
        model.removeFromGroup(tab(model, "e"))
        #expect(model.groups.isEmpty)
        #expect(model.tabs.count == 5)
    }

    @Test func collapsingSelectsAnotherTab() {
        let model = window("abcd", selected: 1)
        let group = model.newGroup(with: tab(model, "b"))
        model.add(tab(model, "c"), to: group.id)
        model.setCollapsed(group.id, true)
        #expect(model.selectedTab?.title == "d")
        #expect(model.stripItems.count == 3)
        model.selectNextTab()
        #expect(model.selectedTab?.title == "a")
        model.selectPreviousTab()
        #expect(model.selectedTab?.title == "d")
        // Closing the last visible neighbour passes over the hidden ones.
        model.close(tab(model, "d"))
        #expect(model.selectedTab?.title == "a")
        // Selecting a hidden tab unfolds its group.
        model.select(tab(model, "c"))
        #expect(model.groups.first?.collapsed == false)
    }

    @Test func sessionKeepsGroupsAndColours() throws {
        let model = window("abc")
        let group = model.newGroup(with: tab(model, "b"))
        model.updateGroup(group.id) { $0.name = "Trip"; $0.colour = "#123456"; $0.collapsed = true }
        model.setPinned(tab(model, "c"), true)
        model.setPinColour(tab(model, "c"), "#d93025")
        let saved = try JSONDecoder().decode(SessionSnapshot.Window.self, from: JSONEncoder().encode(#require(model.sessionWindow())))
        let restored = BrowserWindowModel(restoring: saved)
        #expect(order(restored) == "cab")
        #expect(restored.groups == model.groups)
        #expect(tab(restored, "c").pinColour == "#d93025")
        #expect(restored.group(of: tab(restored, "b"))?.name == "Trip")
        // Files from before groups.
        let old = #"{"selected":0,"tabs":[{"url":"https://a.test/","title":"a","pinned":true}]}"#
        #expect(try JSONDecoder().decode(SessionSnapshot.Window.self, from: Data(old.utf8)).groups == nil)
    }

    @Test func colours() {
        #expect(TabColour.valid("#1a73e8") != nil)
        for bad in ["1a73e8", "#1A73E8", "#1a73e", "#1a73e8f", "#gggggg", "red", ""] { #expect(TabColour.valid(bad) == nil) }
        #expect(TabColour.prefersBlackText(on: "#ffffff"))
        #expect(!TabColour.prefersBlackText(on: "#000000"))
        #expect(TabColour.hex(TabColour.color("#1a73e8")) == "#1a73e8")
    }
}
