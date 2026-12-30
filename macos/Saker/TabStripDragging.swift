import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Which tabs the strip hides, and how far its arrows move it.
struct TabStripOverflow: Equatable {
    /// Where the visible part starts, from the start of the tabs.
    var offset: CGFloat = 0
    var content: CGFloat = 0
    /// The width tabs show in, without the arrows.
    var visible: CGFloat = 0
    var arrows: CGFloat = 0

    /// The arrows show together, so their coming and going doesn't move the tabs at either end.
    var overflows: Bool { content > visible + arrows }
    /// The gaps at the ends don't count.
    var before: Bool { overflows && offset > 8 }
    var after: Bool { overflows && offset + visible < content - 8 }

    /// Most of a stripful at a time, so a tab or so stays in view.
    func target(forward: Bool) -> CGFloat {
        let step = max(visible * 0.8, 120)
        return min(max(0, offset + (forward ? step : -step)), max(0, content - visible))
    }
}

/// An arrow at the end of the tab strip, shown while the tabs don't fit, and dimmed when none are hidden that
/// way. A tab dragged onto it scrolls too.
struct TabScrollButton: View {
    let forward: Bool
    let enabled: Bool
    let model: BrowserWindowModel
    let scroll: () -> Void
    @State private var dragOver = false

    var body: some View {
        Button(action: scroll) {
            Image(systemName: forward ? "chevron.right" : "chevron.left")
                .font(.callout.weight(.bold))
                .frame(width: 24, height: 24)
                .background(Color.primary.opacity(!enabled ? 0.04 : dragOver ? 0.25 : 0.12), in: RoundedRectangle(cornerRadius: 6))
                .contentShape(Rectangle())
                .opacity(enabled ? 1 : 0.35)
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
        .padding(.horizontal, 2)
        .help(forward ? "Show more tabs to the right" : "Show more tabs to the left")
        .accessibilityLabel(forward ? "Show more tabs to the right" : "Show more tabs to the left")
        .onDrop(of: [.text], isTargeted: $dragOver) { _ in false }
        .task(id: dragOver) {
            while dragOver, model.draggedTab != nil, !Task.isCancelled {
                scroll()
                try? await Task.sleep(for: .milliseconds(600))
            }
        }
    }
}

/// Where a dragged tab would land.
enum TabDrop: Equatable {
    case beside(BrowserTab.ID, after: Bool)
    case into(UUID)
}

/// The line in the gap where a dragged tab will land, in the group's colour if the tab would join one.
struct TabDropLine: View {
    let tab: BrowserTab
    let model: BrowserWindowModel

    var body: some View {
        Capsule()
            .fill(model.group(of: tab).map { TabColour.color($0.colour) } ?? Color.accentColor)
            .frame(width: 4)
            .padding(.vertical, -2)
            .accessibilityHidden(true)
    }
}

struct TabDropDelegate: DropDelegate {
    let model: BrowserWindowModel
    /// Where a tab let go this far along the view would land.
    let place: (CGFloat) -> TabDrop

    /// Only this window's own tabs; other dragged text is not for the strip.
    func validateDrop(info: DropInfo) -> Bool { model.draggedTab != nil }

    func dropEntered(info: DropInfo) { _ = dropUpdated(info: info) }

    func dropUpdated(info: DropInfo) -> DropProposal? {
        let drop = place(info.location.x), allowed = model.canDrop(at: drop)
        let shown = allowed ? drop : nil
        if model.tabDrop != shown { model.tabDrop = shown }
        return DropProposal(operation: .move)
    }

    func dropExited(info: DropInfo) { model.tabDrop = nil }

    func performDrop(info: DropInfo) -> Bool {
        let drop = place(info.location.x)
        model.tabDrop = nil
        return model.dropTab(at: drop)
    }
}

extension BrowserTab {
    var stripWidth: CGFloat { isPinned ? 110 : 200 }
}

extension BrowserWindowModel {
    func startDragging(_ tab: BrowserTab) -> NSItemProvider {
        draggedTab = tab.id
        // Nothing reports a drag that is let go elsewhere or cancelled, so wait for the mouse button.
        Task { [weak self] in
            while NSEvent.pressedMouseButtons & 1 != 0 { try? await Task.sleep(for: .milliseconds(100)) }
            // The drop, if there was one, comes just after.
            try? await Task.sleep(for: .milliseconds(300))
            guard self?.draggedTab == tab.id else { return }
            self?.draggedTab = nil
            self?.tabDrop = nil
        }
        return NSItemProvider(object: tab.id.uuidString as NSString)
    }

    func canDrop(at drop: TabDrop) -> Bool {
        guard let id = draggedTab, let tab = tabs.first(where: { $0.id == id }) else { return false }
        switch drop {
        case .beside(let target, let after): return tabs.first { $0.id == target }.map { canMove(id, beside: $0, after: after) } ?? false
        case .into(let group): return tab.groupID != group
        }
    }

    func dropTab(at drop: TabDrop) -> Bool {
        guard canDrop(at: drop), let id = draggedTab, let tab = tabs.first(where: { $0.id == id }) else { return false }
        draggedTab = nil
        switch drop {
        case .beside(let target, let after): tabs.first { $0.id == target }.map { move(id, beside: $0, after: after) }
        case .into(let group): add(tab, to: group)
        }
        return true
    }
}
