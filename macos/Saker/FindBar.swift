import AppKit
import SwiftUI

/// The find-in-page bar above the page: Return finds the next match, Shift-Return the previous one, Escape closes it.
struct FindBar: View {
    let tab: BrowserTab

    var body: some View {
        HStack(spacing: 8) {
            FindField(tab: tab)
                .frame(maxWidth: 280)
            if tab.findNotFound {
                Text("Not found")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .accessibilityAddTraits(.updatesFrequently)
            }
            Spacer()
            Button("Previous", systemImage: "chevron.up") { tab.find(backwards: true) }
                .labelStyle(.iconOnly)
                .help("Find Previous (⇧⌘G)")
                .disabled(tab.findQuery.isEmpty)
            Button("Next", systemImage: "chevron.down") { tab.find() }
                .labelStyle(.iconOnly)
                .help("Find Next (⌘G)")
                .disabled(tab.findQuery.isEmpty)
            Button("Done") { tab.hideFind() }
        }
        .buttonStyle(.borderless)
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(.bar)
    }
}

private struct FindField: NSViewRepresentable {
    let tab: BrowserTab

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> FindSearchField {
        let field = FindSearchField()
        field.placeholderString = "Find in page"
        field.sendsSearchStringImmediately = false
        field.sendsWholeSearchString = true
        field.delegate = context.coordinator
        field.setAccessibilityLabel("Find in page")
        return field
    }

    func updateNSView(_ field: FindSearchField, context: Context) {
        let coordinator = context.coordinator
        coordinator.tab = tab
        if field.stringValue != tab.findQuery, field.currentEditor() == nil { field.stringValue = tab.findQuery }
        if coordinator.focusRequest != tab.findFocusRequest {
            coordinator.focusRequest = tab.findFocusRequest
            field.focusWhenInWindow()
        }
    }

    @MainActor
    final class Coordinator: NSObject, NSSearchFieldDelegate {
        var tab: BrowserTab?
        var focusRequest = 0

        func controlTextDidChange(_ notification: Notification) {
            guard let field = notification.object as? NSSearchField, let tab else { return }
            tab.findQuery = field.stringValue
            tab.find()
        }

        func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
            guard let tab else { return false }
            switch selector {
            case #selector(NSResponder.insertNewline(_:)):
                let backwards = NSApp.currentEvent?.modifierFlags.contains(.shift) == true
                tab.find(backwards: backwards)
                return true
            case #selector(NSResponder.cancelOperation(_:)):
                tab.hideFind()
                return true
            default:
                return false
            }
        }
    }
}

/// A search field that takes focus as soon as it is in a window (the bar may have just appeared).
final class FindSearchField: NSSearchField {
    private var wantsFocus = false

    func focusWhenInWindow() {
        wantsFocus = true
        DispatchQueue.main.async { [weak self] in self?.applyFocus() }
    }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        if wantsFocus { DispatchQueue.main.async { [weak self] in self?.applyFocus() } }
    }

    private func applyFocus() {
        guard wantsFocus, let window else { return }
        wantsFocus = false
        window.makeFirstResponder(self)
        currentEditor()?.selectAll(nil)
    }
}
