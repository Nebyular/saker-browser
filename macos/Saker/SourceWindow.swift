import AppKit

/// A read-only window with a page's source in a monospaced font.
@MainActor
enum SourceWindow {
    private static var open: [(window: NSWindow, owner: ObjectIdentifier?)] = []

    /// Closes the source windows opened from a private window, with it.
    static func close(for owner: BrowserWindowModel) {
        for entry in open where entry.owner == ObjectIdentifier(owner) { entry.window.close() }
    }

    static func show(text: String, for url: URL, from tab: BrowserTab? = nil) {
        let owner = tab?.window.flatMap { $0.isPrivate ? $0 : nil }
        // The private window closed while its page's source was being read.
        if tab?.isPrivate == true, owner.map({ !BrowserWindowModel.orderedOpenWindows().contains($0) }) ?? true { return }
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 820, height: 640),
                              styleMask: [.titled, .closable, .resizable, .miniaturizable], backing: .buffered, defer: false)
        window.title = "Source of \(url.absoluteString)" + (owner == nil ? "" : " (Private)")
        // macOS keeps the title of a window it restores.
        window.isRestorable = false
        window.isReleasedWhenClosed = false
        let scroll = NSTextView.scrollableTextView()
        if let textView = scroll.documentView as? NSTextView {
            textView.isEditable = false
            textView.isRichText = false
            textView.font = .monospacedSystemFont(ofSize: 12, weight: .regular)
            textView.textContainerInset = NSSize(width: 8, height: 8)
            textView.string = text
            textView.setAccessibilityLabel("Page source")
        }
        window.contentView = scroll
        window.center()
        window.makeKeyAndOrderFront(nil)
        open.append((window, owner.map(ObjectIdentifier.init)))
        NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: window, queue: .main) { [weak window] _ in
            MainActor.assumeIsolated { open.removeAll { $0.window === window } }
        }
    }
}
