import AppKit

/// A read-only window with a page's source in a monospaced font.
@MainActor
enum SourceWindow {
    private static var open: [NSWindow] = []

    static func show(text: String, for url: URL) {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 820, height: 640),
                              styleMask: [.titled, .closable, .resizable, .miniaturizable], backing: .buffered, defer: false)
        window.title = "Source of \(url.absoluteString)"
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
        open.append(window)
        NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: window, queue: .main) { [weak window] _ in
            MainActor.assumeIsolated { open.removeAll { $0 === window } }
        }
    }
}
