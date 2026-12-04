import AppKit
import SwiftUI

/// The address bar. An AppKit text field, because SwiftUI focus cannot reliably take keyboard focus from a web view
/// or inside a toolbar, and the bar must select its text whenever it is focused (⌘L, a new tab).
struct AddressField: NSViewRepresentable {
    let tab: BrowserTab?
    /// Changes whenever the window asks for the address bar to be focused.
    let focusRequest: Int

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> AddressTextField {
        let field = AddressTextField()
        field.placeholderString = "Search or enter address"
        field.bezelStyle = .roundedBezel
        field.lineBreakMode = .byTruncatingTail
        field.usesSingleLineMode = true
        field.cell?.isScrollable = true
        field.isAutomaticTextCompletionEnabled = false
        field.delegate = context.coordinator
        field.setAccessibilityLabel("Address and search")
        return field
    }

    func updateNSView(_ field: AddressTextField, context: Context) {
        let coordinator = context.coordinator
        let tabChanged = coordinator.tab !== tab
        coordinator.tab = tab
        if let tab {
            let text = tab.isEditingAddress ? tab.addressDraft : tab.displayAddress
            // Show the page's address unless the user is typing in this tab.
            if tabChanged || !tab.isEditingAddress, field.stringValue != text { field.stringValue = text }
        } else if field.stringValue != "" {
            field.stringValue = ""
        }
        if coordinator.focusRequest != focusRequest {
            coordinator.focusRequest = focusRequest
            field.focusWhenInWindow()
        }
    }

    @MainActor
    final class Coordinator: NSObject, NSTextFieldDelegate {
        var tab: BrowserTab? {
            didSet { if tab !== oldValue { suggestions.hide() } }
        }
        var focusRequest = 0
        let suggestions = AddressSuggestions()

        override init() {
            super.init()
            suggestions.model.pick = { [weak self] item in self?.open(item) }
        }

        private func open(_ item: Suggestion) {
            suggestions.hide()
            tab?.submitAddress(item.url)
        }

        func controlTextDidChange(_ notification: Notification) {
            guard let field = notification.object as? NSTextField, let tab else { return }
            tab.addressDraft = field.stringValue
            tab.isEditingAddress = true
            suggestions.update(for: field.stringValue, below: field)
        }

        func controlTextDidEndEditing(_ notification: Notification) {
            tab?.isEditingAddress = false
            suggestions.hide()
        }

        func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
            guard let tab, let field = control as? NSTextField else { return false }
            switch selector {
            case #selector(NSResponder.moveDown(_:)) where suggestions.isVisible:
                suggestions.moveSelection(1)
                return true
            case #selector(NSResponder.moveUp(_:)) where suggestions.isVisible:
                suggestions.moveSelection(-1)
                return true
            case #selector(NSResponder.insertNewline(_:)):
                if let item = suggestions.selectedItem { open(item); return true }
                suggestions.hide()
                tab.submitAddress(field.stringValue)
                return true
            case #selector(NSResponder.cancelOperation(_:)):
                // Escape first closes the suggestions, then puts back the page's address.
                if suggestions.isVisible { suggestions.hide(); return true }
                tab.isEditingAddress = false
                field.stringValue = tab.displayAddress
                textView.selectAll(nil)
                return true
            default:
                return false
            }
        }
    }
}

final class AddressTextField: NSTextField {
    private var wantsFocus = false

    /// Focuses the field and selects its text, now or as soon as it is in a window.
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
