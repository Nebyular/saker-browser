import AppKit
import Observation
import SwiftUI

/// The suggestion list under the address bar: a borderless child panel that never takes focus from the field.
@MainActor
final class AddressSuggestions {
    @Observable @MainActor
    final class Model {
        var items: [Suggestion] = []
        var selected: Int?
        var pick: (Suggestion) -> Void = { _ in }
    }

    let model = Model()
    private var panel: NSPanel?
    private weak var field: NSTextField?
    private static let rowHeight: CGFloat = 40

    var isVisible: Bool { panel?.isVisible == true }

    var selectedItem: Suggestion? {
        model.selected.flatMap { model.items.indices.contains($0) ? model.items[$0] : nil }
    }

    func update(for text: String, below field: NSTextField, inPrivateWindow: Bool) {
        self.field = field
        model.selected = nil
        // An add-on's keyword: its own suggestions (omnibox), which it gives while the user types.
        if let match = ExtensionSurfaces.shared.omniboxMatch(text, inPrivateWindow: inPrivateWindow) {
            let keyword = String(text.trimmingCharacters(in: .whitespaces).prefix { $0 != " " })
            let first = Suggestion(title: ExtensionSurfaces.shared.omniboxHint(match), url: keyword + " " + match.input, source: .addOn)
            model.items = [first]
            show(below: field)
            ExtensionSurfaces.shared.requestSuggestions(match.input, for: match.context) { [weak self, weak field] list in
                guard let self, let field, field.stringValue == text else { return }
                self.model.items = [first] + list.map { Suggestion(title: $0.description, url: keyword + " " + $0.content, source: .addOn) }
                    .filter { $0.url != first.url }
                self.show(below: field)
            }
            return
        }
        ExtensionSurfaces.shared.omniboxEnded()
        model.items = ProfileStore.shared.suggestions(for: text)
        if model.items.isEmpty { hide() } else { show(below: field) }
    }

    func moveSelection(_ offset: Int) {
        guard !model.items.isEmpty else { return }
        let count = model.items.count
        if let current = model.selected {
            let next = current + offset
            model.selected = next < 0 || next >= count ? nil : next
        } else {
            model.selected = offset > 0 ? 0 : count - 1
        }
        // Focus stays in the address field, so VoiceOver is told which suggestion is highlighted.
        let message = selectedItem.map { "\($0.title.isEmpty ? $0.url : $0.title), \(Self.sourceName($0.source))" }
            ?? "Typed address"
        NSAccessibility.post(element: NSApp.mainWindow as Any, notification: .announcementRequested,
                             userInfo: [.announcement: message, .priority: NSAccessibilityPriorityLevel.high.rawValue])
    }

    /// An address split after its host and port.
    nonisolated static func parts(of address: String) -> (site: String, rest: String) {
        guard let start = address.range(of: "://")?.upperBound,
              let end = address[start...].firstIndex(where: { "/?#".contains($0) }) else { return (address, "") }
        return (String(address[..<end]), String(address[end...]))
    }

    static func sourceName(_ source: Suggestion.Source) -> String {
        switch source {
        case .bookmark: "bookmark"
        case .history: "history"
        case .addOn: "extension"
        }
    }

    func hide() {
        guard let panel else { return }
        panel.parent?.removeChildWindow(panel)
        panel.orderOut(nil)
        model.selected = nil
    }

    private func show(below field: NSTextField) {
        guard let window = field.window else { return }
        let panel = self.panel ?? makePanel()
        self.panel = panel
        let fieldFrame = window.convertToScreen(field.convert(field.bounds, to: nil))
        let height = CGFloat(model.items.count) * Self.rowHeight + 12
        panel.setFrame(NSRect(x: fieldFrame.minX, y: fieldFrame.minY - height - 4, width: fieldFrame.width, height: height),
                       display: true)
        if panel.parent == nil { window.addChildWindow(panel, ordered: .above) }
        panel.orderFront(nil)
    }

    private func makePanel() -> NSPanel {
        let panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.becomesKeyOnlyIfNeeded = true
        panel.contentView = NSHostingView(rootView: SuggestionList(model: model))
        panel.setAccessibilityLabel("Address suggestions")
        return panel
    }
}

private struct SuggestionList: View {
    @Environment(\.colorSchemeContrast) private var contrast
    private var strong: Bool { contrast == .increased }
    let model: AddressSuggestions.Model

    /// A host too long for the row loses its start, never its end, which says whose site it is.
    private func address(of item: Suggestion) -> some View {
        let parts = item.source == .addOn ? (site: "", rest: item.url) : AddressSuggestions.parts(of: item.url)
        return HStack(spacing: 0) {
            Text(parts.site).truncationMode(.head).layoutPriority(1)
            Text(parts.rest).truncationMode(.tail)
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            ForEach(Array(model.items.enumerated()), id: \.element.id) { index, item in
                HStack(spacing: 10) {
                    Image(systemName: item.source == .bookmark ? "star" : item.source == .addOn ? "puzzlepiece.extension" : "clock")
                        .foregroundStyle(.secondary)
                        .frame(width: 16)
                    VStack(alignment: .leading, spacing: 1) {
                        Text(item.title).lineLimit(1)
                        address(of: item).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                    }
                    Spacer(minLength: 0)
                }
                .padding(.horizontal, 10)
                .frame(height: 40)
                .background(index == model.selected ? Color.accentColor.opacity(strong ? 0.55 : 0.3) : .clear,
                            in: RoundedRectangle(cornerRadius: 6))
                .contentShape(Rectangle())
                .onTapGesture { model.pick(item) }
                .accessibilityElement(children: .combine)
                .accessibilityLabel("\(AddressSuggestions.sourceName(item.source).capitalized): \(item.title), \(item.url)")
                .accessibilityAddTraits(index == model.selected ? [.isButton, .isSelected] : .isButton)
            }
        }
        .padding(6)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 10))
    }
}
