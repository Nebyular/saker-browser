import AppKit
import WebKit

/// WKWebView with Saker's wording in the page context menu: links and images open in tabs, not windows.
final class SakerWebView: WKWebView {
    /// The tab showing this web view, for extension menu items.
    weak var tab: BrowserTab?

    private static let renamed: [String: String] = [
        "WKMenuItemIdentifierOpenLinkInNewWindow": "Open Link in New Tab",
        "WKMenuItemIdentifierOpenImageInNewWindow": "Open Image in New Tab",
        "WKMenuItemIdentifierOpenMediaInNewWindow": "Open Video in New Tab",
        "WKMenuItemIdentifierOpenFrameInNewWindow": "Open Frame in New Tab",
    ]


    override func willOpenMenu(_ menu: NSMenu, with event: NSEvent) {
        super.willOpenMenu(menu, with: event)
        for item in menu.items {
            guard let id = item.identifier?.rawValue else { continue }
            if let title = Self.renamed[id] { item.title = title }
        }
        // Items added by extensions (browser.menus / contextMenus). WebKit adds them itself in some menus (for example
        // in text fields); only the ones it did not add are added here, so none appear twice.
        if let tab {
            let present = Set(menu.items.map(\.title))
            let extensionItems = ExtensionManager.shared.contexts.flatMap { $0.menuItems(for: tab) }.filter { !present.contains($0.title) }
            if !extensionItems.isEmpty {
                menu.addItem(.separator())
                extensionItems.forEach(menu.addItem)
            }
        }
    }
}
