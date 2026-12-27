import AppKit
import SwiftUI

/// The address bar. An AppKit text field, because SwiftUI focus cannot reliably take keyboard focus from a web view
/// or inside a toolbar, and the bar must select its text whenever it is focused (⌘L, a new tab).
struct AddressField: NSViewRepresentable {
    let tab: BrowserTab?
    /// Changes whenever the window asks for the address bar to be focused.
    let focusRequest: Int
    /// Room kept free at the field's right end for the buttons drawn over it (the star, the zoom level).
    var trailingInset: CGFloat = 0

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> AddressTextField {
        let field = AddressTextField()
        field.placeholderString = "Search or enter address"
        field.bezelStyle = .roundedBezel
        // Not being edited, the bar shows the site's host; a long host keeps its end (the site's own domain) in view.
        field.lineBreakMode = .byTruncatingHead
        field.usesSingleLineMode = true
        field.cell?.isScrollable = true
        field.isAutomaticTextCompletionEnabled = false
        field.delegate = context.coordinator
        field.setAccessibilityLabel("Address and search")
        return field
    }

    func updateNSView(_ field: AddressTextField, context: Context) {
        let coordinator = context.coordinator
        if let cell = field.cell as? AddressFieldCell, cell.trailingInset != trailingInset {
            cell.trailingInset = trailingInset
            field.needsDisplay = true
        }
        let tabChanged = coordinator.tab !== tab
        coordinator.tab = tab
        if let tab {
            field.fullAddress = tab.displayAddress
            field.resized = { [weak coordinator, weak field] in
                guard let field, let tab = coordinator?.tab, field.currentEditor() == nil, !tab.isEditingAddress else { return }
                field.showPage(of: tab)
            }
            // Show the page's address unless the user is typing in this tab.
            if tab.isEditingAddress || field.currentEditor() != nil {
                let text = tab.isEditingAddress ? tab.addressDraft : tab.displayAddress
                field.lineBreakMode = .byTruncatingTail
                if tabChanged || !tab.isEditingAddress, field.stringValue != text { field.stringValue = text }
            } else {
                field.showPage(of: tab)
            }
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
            suggestions.update(for: field.stringValue, below: field, inPrivateWindow: tab.window?.isPrivate == true)
        }

        func controlTextDidEndEditing(_ notification: Notification) {
            tab?.isEditingAddress = false
            suggestions.hide()
            // Back to the short form of the address.
            if let field = notification.object as? AddressTextField, let tab {
                field.showPage(of: tab)
            }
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

/// The address field's cell: text stops short of the buttons drawn over the field's right end.
final class AddressFieldCell: NSTextFieldCell {
    var trailingInset: CGFloat = 0

    private func inset(_ rect: NSRect) -> NSRect {
        var rect = rect
        rect.size.width = max(0, rect.size.width - trailingInset)
        return rect
    }

    override func drawingRect(forBounds rect: NSRect) -> NSRect { inset(super.drawingRect(forBounds: rect)) }

    override func edit(withFrame rect: NSRect, in controlView: NSView, editor textObj: NSText, delegate: Any?, event: NSEvent?) {
        super.edit(withFrame: inset(rect), in: controlView, editor: textObj, delegate: delegate, event: event)
    }

    override func select(withFrame rect: NSRect, in controlView: NSView, editor textObj: NSText, delegate: Any?, start selStart: Int, length selLength: Int) {
        super.select(withFrame: inset(rect), in: controlView, editor: textObj, delegate: delegate, start: selStart, length: selLength)
    }
}

final class AddressTextField: NSTextField {
    override class var cellClass: AnyClass? {
        get { AddressFieldCell.self }
        set {}
    }

    private var wantsFocus = false
    /// The page's whole address, put in the field when editing starts.
    var fullAddress = ""

    override func becomeFirstResponder() -> Bool {
        if stringValue != fullAddress, !fullAddress.isEmpty { stringValue = fullAddress }
        lineBreakMode = .byTruncatingTail
        let accepted = super.becomeFirstResponder()
        if accepted { currentEditor()?.selectAll(nil) }
        return accepted
    }

    /// Fits the address again: a narrower bar could cut off the end of the host.
    var resized: (() -> Void)?

    override func setFrameSize(_ size: NSSize) {
        let changed = size.width != frame.width
        super.setFrameSize(size)
        if changed { resized?() }
    }

    /// The page's address when nobody is typing: whole if the user chose that and it fits, otherwise its host. A blank
    /// page has no address, only the site that opened it.
    func showPage(of tab: BrowserTab) {
        let address = tab.displayAddress
        let full = ProfileStore.shared.settings.showFullAddress && !address.isEmpty && fits(address)
        let text = full ? address : tab.displayHost
        // The end of a host says whose it is; a file's or server's path could end in another site's name.
        let isWebsite = ["http", "https"].contains(tab.url?.scheme?.lowercased() ?? "https")
        lineBreakMode = full || !isWebsite ? .byTruncatingTail : .byTruncatingHead
        if stringValue != text { stringValue = text }
    }

    /// Whether `text` fits the field without truncation.
    func fits(_ text: String) -> Bool {
        let width = (text as NSString).size(withAttributes: [.font: font ?? NSFont.systemFont(ofSize: NSFont.systemFontSize)]).width
        return width <= bounds.width - 12 - ((cell as? AddressFieldCell)?.trailingInset ?? 0)
    }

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
