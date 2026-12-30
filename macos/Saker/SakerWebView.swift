import AppKit
import WebKit

/// WKWebView with Saker's wording in the page context menu: links and images open in tabs, not windows.
final class SakerWebView: WKWebView {
    /// The tab showing this web view, for extension menu items.
    weak var tab: BrowserTab?
    /// When the user last clicked or typed in this page. Scripts cannot set it (see `BrowserTab.userActed`).
    private(set) var lastUserAction: Date?
    /// A new page doesn't inherit the click that opened it.
    func forgetUserAction() { lastUserAction = nil }

    override func mouseDown(with event: NSEvent) { lastUserAction = Date(); super.mouseDown(with: event) }
    override func mouseUp(with event: NSEvent) { lastUserAction = Date(); super.mouseUp(with: event) }
    override func rightMouseDown(with event: NSEvent) { lastUserAction = Date(); super.rightMouseDown(with: event) }
    override func otherMouseUp(with event: NSEvent) { lastUserAction = Date(); super.otherMouseUp(with: event) }
    private let swipe = TabSwipe()
    override func scrollWheel(with event: NSEvent) { swipe.scrolled(event, in: self); super.scrollWheel(with: event) }
    override func keyDown(with event: NSEvent) { lastUserAction = Date(); super.keyDown(with: event) }

    private static let renamed: [String: String] = [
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
        arrangeLinkItems(in: menu)
        // Items added by extensions (browser.menus / contextMenus). WebKit adds them itself in some menus (for example
        // in text fields); only the ones it did not add are added here, so none appear twice.
        if let tab {
            let present = menu.items
            // In a private window, only extensions the user allowed there.
            let offered = ExtensionManager.shared.contexts.filter { tab.window?.isPrivate != true || $0.hasAccessToPrivateData }
                .flatMap { context in context.menuItems(for: tab).map { (item: $0, id: context.uniqueIdentifier) } }
            let extensionItems = offered.filter { item in !present.contains { $0.title == item.item.title } }.map(\.item)
            // Whichever copy of an item is in the menu, choosing it counts as using its extension.
            ExtensionGestures.shared.showing(offered + offered.flatMap { offer in
                present.filter { $0.title == offer.item.title }.map { (item: $0, id: offer.id) }
            })
            if !extensionItems.isEmpty {
                menu.addItem(.separator())
                extensionItems.forEach(menu.addItem)
            }
        }
    }

    /// A link's menu: Open Link in New Tab (behind this one), New Window and Private Window, in place of WebKit's
    /// Open Link (the same as clicking it) and Open Link in New Window. Each runs WebKit's own "open in a new window"
    /// for the link and tells the tab where it should go.
    private func arrangeLinkItems(in menu: NSMenu) {
        guard let tab, let original = menu.items.first(where: { $0.identifier?.rawValue == "WKMenuItemIdentifierOpenLinkInNewWindow" }),
              let action = original.action, let index = menu.items.firstIndex(of: original) else { return }
        menu.items.filter { $0.identifier?.rawValue == "WKMenuItemIdentifierOpenLink" }.forEach(menu.removeItem)
        let position = menu.items.firstIndex(of: original) ?? index
        menu.removeItem(original)
        let choices: [(String, BrowserTab.LinkTarget)] = [
            ("Open Link in New Tab", .backgroundTab),
            (tab.window?.isPrivate == true ? "Open Link in New Private Window" : "Open Link in New Window", .newWindow),
            ("Open Link in Private Window", .privateWindow),
        ].filter { !(tab.window?.isPrivate == true && $0.1 == .privateWindow) }
        for (offset, choice) in choices.enumerated() {
            let item = LinkMenuItem(title: choice.0) { [weak tab, weak original] in
                guard let tab, let original else { return }
                tab.menuLinkTarget = choice.1
                NSApp.sendAction(action, to: original.target, from: original)
                // WebKit asks for the new window shortly after; if it never does (not a web link), the choice lapses so
                // a later window the page opens isn't redirected.
                DispatchQueue.main.asyncAfter(deadline: .now() + 3) { [weak tab] in
                    if tab?.menuLinkTarget == choice.1 { tab?.menuLinkTarget = nil }
                }
            }
            menu.insertItem(item, at: position + offset)
        }
    }
}

/// A menu item that runs a closure.
private final class LinkMenuItem: NSMenuItem {
    private let run: () -> Void

    init(title: String, run: @escaping () -> Void) {
        self.run = run
        super.init(title: title, action: #selector(runAction), keyEquivalent: "")
        target = self
    }

    required init(coder: NSCoder) { fatalError("not used") }

    @objc private func runAction() { run() }
}
