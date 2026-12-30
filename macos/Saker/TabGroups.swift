import SwiftUI

/// A named, coloured group of tabs in a window. Its tabs stand together after the pinned tabs.
struct TabGroup: Codable, Equatable, Identifiable, Sendable {
    var id = UUID()
    var name = ""
    var colour = TabColour.presets[0].hex
    /// Local to this device: whether a group is folded away depends on the screen in front of you.
    var collapsed = false
}

/// Colours of tab groups and pinned tabs: `#` and six lower-case hex digits, as Saker Sync carries them.
enum TabColour {
    static let presets: [(name: String, hex: String)] = [
        ("Blue", "#1a73e8"), ("Red", "#d93025"), ("Yellow", "#f9ab00"), ("Green", "#188038"),
        ("Pink", "#d01884"), ("Purple", "#9334e6"), ("Cyan", "#007b83"), ("Orange", "#e8710a"),
    ]

    static func valid(_ text: String?) -> String? {
        guard let text, text.utf8.count == 7, text.first == "#",
              text.utf8.dropFirst().allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else { return nil }
        return text
    }

    private static func parts(_ hex: String) -> (Double, Double, Double) {
        let value = valid(hex).flatMap { Int($0.dropFirst(), radix: 16) } ?? 0x1a73e8
        return (Double(value >> 16) / 255, Double((value >> 8) & 255) / 255, Double(value & 255) / 255)
    }

    static func color(_ hex: String) -> Color {
        let (r, g, b) = parts(hex)
        return Color(.sRGB, red: r, green: g, blue: b)
    }

    /// Black or white, whichever reads better on the colour (WCAG contrast).
    static func text(on hex: String) -> Color { prefersBlackText(on: hex) ? .black : .white }

    static func prefersBlackText(on hex: String) -> Bool {
        func linear(_ value: Double) -> Double { value <= 0.04045 ? value / 12.92 : pow((value + 0.055) / 1.055, 2.4) }
        let (r, g, b) = parts(hex)
        let luminance = 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b)
        return (luminance + 0.05) / 0.05 > 1.05 / (luminance + 0.05)
    }

    @MainActor static func hex(_ color: Color) -> String? {
        guard let rgb = NSColor(color).usingColorSpace(.sRGB) else { return nil }
        func byte(_ value: CGFloat) -> Int { Int((min(max(value, 0), 1) * 255).rounded()) }
        return String(format: "#%02x%02x%02x", byte(rgb.redComponent), byte(rgb.greenComponent), byte(rgb.blueComponent))
    }
}

extension BrowserWindowModel {
    /// What the strip shows: tabs, with each group's chip before its first tab; a collapsed group's tabs are left out.
    enum StripItem: Identifiable {
        case group(TabGroup), tab(BrowserTab)
        var id: UUID { switch self { case .group(let group): group.id; case .tab(let tab): tab.id } }
    }

    var stripItems: [StripItem] {
        var items: [StripItem] = [], shown: Set<UUID> = []
        for tab in tabs {
            if let group = group(of: tab) {
                if shown.insert(group.id).inserted { items.append(.group(group)) }
                if group.collapsed { continue }
            }
            items.append(.tab(tab))
        }
        return items
    }

    /// Tabs that aren't folded away in a collapsed group.
    var visibleTabs: [BrowserTab] { tabs.filter { group(of: $0)?.collapsed != true } }

    func group(of tab: BrowserTab) -> TabGroup? { tab.groupID.flatMap { id in groups.first { $0.id == id } } }
    func tabs(in group: UUID) -> [BrowserTab] { tabs.filter { $0.groupID == group } }

    /// Puts pinned tabs first and each group's tabs together, where its first one is, and drops groups with no tabs.
    func arrange() {
        let known = Set(groups.map(\.id))
        for tab in tabs where tab.groupID != nil && (tab.isPinned || !known.contains(tab.groupID!)) { tab.groupID = nil }
        var order = tabs.filter(\.isPinned), placed: Set<UUID> = []
        for tab in tabs where !tab.isPinned {
            guard let id = tab.groupID else { order.append(tab); continue }
            if placed.insert(id).inserted { order += tabs(in: id) }
        }
        if order.map(\.id) != tabs.map(\.id) { setOrder(order) }
        let kept = groups.filter { placed.contains($0.id) }
        if kept.count != groups.count { groups = kept }
    }

    @discardableResult
    func newGroup(with tab: BrowserTab) -> TabGroup {
        let used = Set(groups.map(\.colour))
        let group = TabGroup(colour: TabColour.presets.first { !used.contains($0.hex) }?.hex ?? TabColour.presets[groups.count % 8].hex)
        groups.append(group)
        add(tab, to: group.id)
        editedGroup = group.id
        return group
    }

    func add(_ tab: BrowserTab, to id: UUID) {
        guard tabs.contains(where: { $0 === tab }), groups.contains(where: { $0.id == id }), tab.groupID != id else { return }
        tab.isPinned = false
        tab.pinColour = nil
        // After the group's last tab.
        if let from = tabs.firstIndex(where: { $0 === tab }), let last = tabs.lastIndex(where: { $0.groupID == id }) {
            var order = tabs
            order.remove(at: from)
            order.insert(tab, at: from < last ? last : last + 1)
            setOrder(order)
        }
        tab.groupID = id
        arrange()
        if tab.id == selectedTabID { setCollapsed(id, false) }
        sessionDidChange()
    }

    /// The tab goes right after its group.
    func removeFromGroup(_ tab: BrowserTab) {
        guard let id = tab.groupID else { return }
        SharedTabs.shared.kept(tab)
        if let from = tabs.firstIndex(where: { $0 === tab }), let last = tabs.lastIndex(where: { $0.groupID == id }), from < last {
            var order = tabs
            order.remove(at: from)
            order.insert(tab, at: last)
            setOrder(order)
        }
        tab.groupID = nil
        arrange()
        sessionDidChange()
    }

    func ungroup(_ id: UUID) {
        for tab in tabs(in: id) {
            SharedTabs.shared.kept(tab)
            tab.groupID = nil
        }
        arrange()
        sessionDidChange()
    }

    func closeGroup(_ id: UUID) {
        for tab in tabs(in: id) { requestClose(tab) }
    }

    func newTab(in id: UUID) {
        newTab()
        if let tab = selectedTab { add(tab, to: id) }
    }

    func updateGroup(_ id: UUID, _ change: (inout TabGroup) -> Void) {
        guard let index = groups.firstIndex(where: { $0.id == id }) else { return }
        var group = groups[index]
        change(&group)
        guard group != groups[index] else { return }
        groups[index] = group
        sessionDidChange()
    }

    /// Folding away the selected tab's group selects the nearest tab still in the strip, or a new one.
    func setCollapsed(_ id: UUID, _ collapsed: Bool) {
        updateGroup(id) { $0.collapsed = collapsed }
        guard collapsed, let tab = selectedTab, tab.groupID == id, let index = tabs.firstIndex(where: { $0 === tab }) else { return }
        let next = tabs[index...].first { group(of: $0)?.collapsed != true } ?? tabs[..<index].last { group(of: $0)?.collapsed != true }
        if let next { select(next) } else { newTab() }
    }

    func setPinColour(_ tab: BrowserTab, _ colour: String?) {
        guard tab.isPinned, tab.pinColour != colour else { return }
        tab.pinColour = colour
        sessionDidChange()
    }
}

/// The eight presets and any other colour.
struct TabColourPicker: View {
    let colour: String?
    let choose: (String) -> Void

    var body: some View {
        HStack(spacing: 6) {
            ForEach(TabColour.presets, id: \.hex) { preset in
                Button { choose(preset.hex) } label: {
                    Circle().fill(TabColour.color(preset.hex)).frame(width: 18, height: 18)
                        .overlay { if colour == preset.hex { Circle().strokeBorder(.primary, lineWidth: 2) } }
                }
                .buttonStyle(.plain)
                .help(preset.name)
                .accessibilityLabel(preset.name)
                .accessibilityAddTraits(colour == preset.hex ? .isSelected : [])
            }
            ColorPicker("Other colour", selection: Binding(get: { TabColour.color(colour ?? TabColour.presets[0].hex) },
                                                         set: { if let hex = TabColour.hex($0) { choose(hex) } }), supportsOpacity: false)
                .labelsHidden()
                .help("Other colour")
        }
    }
}

/// A group's chip in the tab strip: click to fold or unfold it.
struct TabGroupChip: View {
    let group: TabGroup
    let model: BrowserWindowModel

    private var count: Int { model.tabs(in: group.id).count }
    private var editing: Binding<Bool> {
        Binding(get: { model.editedGroup == group.id }, set: { if !$0, model.editedGroup == group.id { model.editedGroup = nil } })
    }

    var body: some View {
        Button { model.setCollapsed(group.id, !group.collapsed) } label: {
            HStack(spacing: 4) {
                if group.name.isEmpty { Circle().frame(width: 8, height: 8) } else { Text(group.name).lineLimit(1).frame(maxWidth: 160) }
                if group.collapsed { Text("\(count)").font(.caption2.monospacedDigit()).opacity(0.85) }
            }
            .font(.callout.weight(.medium))
            .fixedSize()
            .foregroundStyle(TabColour.text(on: group.colour))
            .padding(.horizontal, 9)
            .padding(.vertical, 4)
            .background(TabColour.color(group.colour), in: RoundedRectangle(cornerRadius: 7))
            // A tab dropped here joins the group.
            .overlay {
                if model.tabDrop == .into(group.id) { RoundedRectangle(cornerRadius: 9).strokeBorder(Color.accentColor, lineWidth: 2.5).padding(-3) }
            }
        }
        .buttonStyle(.plain)
        .help(group.collapsed ? "Show this group's tabs" : "Hide this group's tabs")
        .contextMenu {
            Button("Edit Group…") { model.editedGroup = group.id }
            Button("New Tab in Group") { model.newTab(in: group.id) }
            Divider()
            Button("Ungroup") { model.ungroup(group.id) }
            Button("Close Group") { model.closeGroup(group.id) }
        }
        .popover(isPresented: editing, arrowEdge: .bottom) { TabGroupEditor(group: group, model: model) }
        .accessibilityLabel("Tab group \(group.name.isEmpty ? "without a name" : group.name), \(count) tabs")
        .accessibilityValue(group.collapsed ? "Collapsed" : "Expanded")
    }
}

private struct TabGroupEditor: View {
    let group: TabGroup
    let model: BrowserWindowModel
    @State private var name = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            TextField("Name this group", text: $name)
                .textFieldStyle(.roundedBorder)
                .onSubmit { model.editedGroup = nil }
                .onChange(of: name) { _, text in
                    let short = String(text.prefix(64))
                    if short != text { name = short }
                    model.updateGroup(group.id) { $0.name = short }
                }
            TabColourPicker(colour: group.colour) { hex in model.updateGroup(group.id) { $0.colour = hex } }
            Divider()
            Button("New Tab in Group") { model.editedGroup = nil; model.newTab(in: group.id) }
            Button("Ungroup") { model.editedGroup = nil; model.ungroup(group.id) }
            Button("Close Group") { model.editedGroup = nil; model.closeGroup(group.id) }
        }
        .buttonStyle(.borderless)
        .padding(14)
        .frame(width: 280)
        .onAppear { name = group.name }
    }
}
