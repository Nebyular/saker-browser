import AppKit
import SwiftUI
import WebKit

/// An extension's sidebar open in a browser window (Firefox's sidebar_action, Chrome's side_panel).
struct ExtensionSidebar: Equatable {
    var contextID: String
    var url: URL
    var title: String
}

/// Parts of Saker's own window that extensions can fill, which the system WebKit leaves to the browser: sidebars,
/// address-bar keywords (omnibox) and themes. Their APIs reach Saker through its services port (`ExtensionServices`).
@MainActor @Observable
final class ExtensionSurfaces {
    static let shared = ExtensionSurfaces()

    // MARK: Sidebars

    /// Panels and titles set with sidebarAction.setPanel/setTitle or sidePanel.setOptions, by extension.
    @ObservationIgnored private var panels: [String: URL] = [:]
    @ObservationIgnored private var titles: [String: String] = [:]
    /// sidePanel.setPanelBehavior({openPanelOnActionClick}).
    @ObservationIgnored private var opensOnActionClick: Set<String> = []

    private static func manifestPanel(_ manifest: [String: Any]) -> String? {
        ((manifest["sidebar_action"] as? [String: Any])?["default_panel"] as? String)
            ?? ((manifest["side_panel"] as? [String: Any])?["default_path"] as? String)
    }

    /// An extension page address from a path in the manifest or an API call; nil for anything but the extension's own.
    static func pageURL(_ path: String, in context: WKWebExtensionContext) -> URL? { pageURL(path, base: context.baseURL) }

    nonisolated static func pageURL(_ path: String, base: URL) -> URL? {
        guard let url = URL(string: path.hasPrefix("/") ? String(path.dropFirst()) : path, relativeTo: base)?.absoluteURL,
              isOwnPage(url, base: base) else { return nil }
        return url
    }

    nonisolated static func isOwnPage(_ url: URL, base: URL) -> Bool {
        url.scheme?.lowercased() == base.scheme?.lowercased() && url.host()?.lowercased() == base.host()?.lowercased()
    }

    func panel(for context: WKWebExtensionContext) -> URL? {
        if let set = panels[context.uniqueIdentifier] { return set }
        return Self.manifestPanel(context.webExtension.manifest).flatMap { Self.pageURL($0, in: context) }
    }

    func title(for context: WKWebExtensionContext) -> String {
        titles[context.uniqueIdentifier]
            ?? ((context.webExtension.manifest["sidebar_action"] as? [String: Any])?["default_title"] as? String)
            ?? context.webExtension.shownName
    }

    /// The sidebar's name as Saker shows it: always the extension's own, with the title it gave after it.
    func label(for context: WKWebExtensionContext) -> String {
        Self.label(name: context.webExtension.shownName, title: title(for: context))
    }

    nonisolated static func label(name: String, title: String) -> String {
        let title = ExtensionName.clean(title)
        return title == name ? name : "\(name): \(title)"
    }

    /// Extensions with a sidebar, for View › Sidebar.
    var sidebarContexts: [WKWebExtensionContext] {
        ExtensionManager.shared.contexts.filter { panel(for: $0) != nil }
    }

    func open(_ context: WKWebExtensionContext, in window: BrowserWindowModel? = BrowserWindowModel.lastActive) {
        guard let window, !window.isPrivate || context.hasAccessToPrivateData, let url = panel(for: context) else { return }
        window.sidebar = ExtensionSidebar(contextID: context.uniqueIdentifier, url: url, title: label(for: context))
    }

    func close(_ context: WKWebExtensionContext, inPrivateWindowsOnly: Bool = false) {
        for window in BrowserWindowModel.orderedOpenWindows()
        where window.sidebar?.contextID == context.uniqueIdentifier && (window.isPrivate || !inPrivateWindowsOnly) {
            window.sidebar = nil
        }
    }

    func toggle(_ context: WKWebExtensionContext, in window: BrowserWindowModel? = BrowserWindowModel.lastActive) {
        if window?.sidebar?.contextID == context.uniqueIdentifier { window?.sidebar = nil } else { open(context, in: window) }
    }

    /// The toolbar button opens the side panel instead of a popup when the extension asked for it.
    func actionClicked(_ context: WKWebExtensionContext) -> Bool {
        guard opensOnActionClick.contains(context.uniqueIdentifier) else { return false }
        toggle(context)
        return true
    }

    /// An extension was turned off or removed: its sidebar closes and its theme ends.
    func extensionUnloaded(_ context: WKWebExtensionContext) {
        close(context)
        panels[context.uniqueIdentifier] = nil
        titles[context.uniqueIdentifier] = nil
        opensOnActionClick.remove(context.uniqueIdentifier)
        defaultSuggestions[context.uniqueIdentifier] = nil
        if typingTo === context { typingTo = nil; suggestionHandler = nil }
        if themeOwner == context.uniqueIdentifier { theme = nil; themeOwner = nil }
    }

    private func refreshOpenSidebars(of context: WKWebExtensionContext) {
        for window in BrowserWindowModel.orderedOpenWindows() where window.sidebar?.contextID == context.uniqueIdentifier {
            if let url = panel(for: context) { window.sidebar = ExtensionSidebar(contextID: context.uniqueIdentifier, url: url, title: label(for: context)) }
        }
    }

    /// A sidebar opens only when the user has just used the extension, as in Firefox. VoiceOver presses buttons without
    /// a click Saker can see, so with it on the extension's word is taken; the sidebar names the extension either way.
    private func requireGesture(_ call: String, _ context: WKWebExtensionContext) throws {
        guard ExtensionGestures.shared.isRecent(context.uniqueIdentifier) || NSWorkspace.shared.isVoiceOverEnabled else {
            throw ExtensionServices.ServiceError(message: "\(call) may only be called after a click or key press")
        }
    }

    func sidebarCall(_ call: String, _ args: [Any], context: WKWebExtensionContext) throws -> Any {
        let details = args.first as? [String: Any] ?? [:]
        let id = context.uniqueIdentifier
        let window = BrowserWindowModel.lastActive
        switch call {
        case "sidebarAction.open", "sidePanel.open":
            try requireGesture(call, context)
            open(context)
            return NSNull()
        case "sidebarAction.close":
            close(context)
            return NSNull()
        case "sidebarAction.toggle":
            if window?.sidebar?.contextID != id { try requireGesture(call, context) }
            toggle(context)
            return NSNull()
        case "sidebarAction.isOpen":
            return window?.sidebar?.contextID == id
        case "sidebarAction.setPanel":
            if let path = details["panel"] as? String, let url = Self.pageURL(path, in: context) { panels[id] = url } else { panels[id] = nil }
            refreshOpenSidebars(of: context)
            return NSNull()
        case "sidebarAction.getPanel":
            return panel(for: context)?.absoluteString ?? ""
        case "sidebarAction.setTitle":
            titles[id] = details["title"] as? String
            refreshOpenSidebars(of: context)
            return NSNull()
        case "sidebarAction.getTitle":
            return title(for: context)
        case "sidebarAction.setIcon":
            return NSNull()
        case "sidePanel.setOptions":
            if let path = details["path"] as? String, let url = Self.pageURL(path, in: context) { panels[id] = url }
            if details["enabled"] as? Bool == false { close(context) } else { refreshOpenSidebars(of: context) }
            return NSNull()
        case "sidePanel.getOptions":
            return ["path": panel(for: context)?.absoluteString ?? "", "enabled": panel(for: context) != nil]
        case "sidePanel.setPanelBehavior":
            if let opens = details["openPanelOnActionClick"] as? Bool {
                if opens { opensOnActionClick.insert(id) } else { opensOnActionClick.remove(id) }
            }
            return NSNull()
        case "sidePanel.getPanelBehavior":
            return ["openPanelOnActionClick": opensOnActionClick.contains(id)]
        default:
            throw ExtensionServices.ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    // MARK: Omnibox

    @ObservationIgnored private var defaultSuggestions: [String: String] = [:]

    /// "keyword rest of the text": the extension whose omnibox keyword starts the text, and the rest. Only a keyword the
    /// user was shown counts, and in a private window only an extension allowed there.
    func omniboxMatch(_ text: String, inPrivateWindow: Bool) -> (context: WKWebExtensionContext, input: String)? {
        guard let typed = Self.keywordAndInput(text) else { return nil }
        for context in ExtensionManager.shared.contexts where !inPrivateWindow || context.hasAccessToPrivateData {
            guard ExtensionAccess.keyword(in: context.webExtension.manifest) == typed.keyword,
                  ExtensionManager.shared.approvedAccess(for: context)?.keyword == typed.keyword else { continue }
            return (context, typed.input)
        }
        return nil
    }

    nonisolated static func keywordAndInput(_ text: String) -> (keyword: String, input: String)? {
        let trimmed = text.trimmingCharacters(in: .whitespaces)
        guard let space = trimmed.firstIndex(of: " ") else { return nil }
        return (trimmed[..<space].lowercased(), trimmed[space...].trimmingCharacters(in: .whitespaces))
    }

    /// The extension the user is typing to (after its keyword), and the latest suggestion request.
    @ObservationIgnored private var typingTo: WKWebExtensionContext?
    @ObservationIgnored private var suggestionRequest = 0
    @ObservationIgnored private var suggestionHandler: (([(content: String, description: String)]) -> Void)?

    /// Asks the extension for suggestions while the user types after its keyword (onInputStarted, onInputChanged).
    func requestSuggestions(_ input: String, for context: WKWebExtensionContext,
                            handler: @escaping ([(content: String, description: String)]) -> Void) {
        let services = ExtensionServices.shared
        if typingTo !== context {
            if let previous = typingTo { services.deliver("omnibox.onInputCancelled", [], to: previous) }
            typingTo = context
            services.deliver("omnibox.onInputStarted", [], to: context)
        }
        suggestionRequest += 1
        suggestionHandler = handler
        services.deliver("omnibox.onInputChanged", [input, suggestionRequest], to: context)
    }

    /// The user stopped typing to an extension without entering anything.
    func omniboxEnded() {
        guard let context = typingTo else { return }
        typingTo = nil
        suggestionHandler = nil
        ExtensionServices.shared.deliver("omnibox.onInputCancelled", [], to: context)
    }

    /// The text typed after an extension's keyword, entered: the extension handles it (omnibox.onInputEntered).
    func enterOmnibox(_ input: String, for context: WKWebExtensionContext) {
        let services = ExtensionServices.shared
        if typingTo !== context { services.deliver("omnibox.onInputStarted", [], to: context) }
        typingTo = nil
        suggestionHandler = nil
        services.deliver("omnibox.onInputEntered", [input, "currentTab"], to: context)
    }

    /// Suggestion descriptions may use Firefox's <match>, <url> and <dim> markup; Saker shows the text.
    nonisolated static func plainDescription(_ text: String) -> String {
        var result = text.replacingOccurrences(of: "<[^>]{0,40}>", with: "", options: .regularExpression)
        for (entity, character) in [("&lt;", "<"), ("&gt;", ">"), ("&quot;", "\""), ("&apos;", "'"), ("&amp;", "&")] {
            result = result.replacingOccurrences(of: entity, with: character)
        }
        return String(result.prefix(200))
    }

    func omniboxCall(_ call: String, _ args: [Any], context: WKWebExtensionContext) throws -> Any {
        switch call {
        case "omnibox.suggest":
            // From the add-on script's suggest(): [request number, [{content, description}]], only for the latest request.
            guard typingTo === context, (args.first as? NSNumber)?.intValue == suggestionRequest else { return NSNull() }
            let list = (args.dropFirst().first as? [[String: Any]] ?? []).prefix(6).compactMap { item -> (content: String, description: String)? in
                guard let content = item["content"] as? String, !content.isEmpty, content.count <= 2048 else { return nil }
                return (content, Self.plainDescription(item["description"] as? String ?? content))
            }
            suggestionHandler?(Array(list))
            return NSNull()
        case "omnibox.setDefaultSuggestion":
            defaultSuggestions[context.uniqueIdentifier] = (args.first as? [String: Any])?["description"] as? String
            return NSNull()
        default:
            throw ExtensionServices.ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    func omniboxHint(_ match: (context: WKWebExtensionContext, input: String)) -> String {
        let name = match.context.webExtension.shownName
        return defaultSuggestions[match.context.uniqueIdentifier].map {
            "\(name): \(ExtensionName.clean($0, limit: 200).replacingOccurrences(of: "%s", with: match.input))"
        } ?? "Return sends “\(match.input)” to \(name)"
    }

    // MARK: Themes

    /// Colours an extension's theme sets for Saker's window (a subset of Firefox's theme keys).
    struct Theme: Equatable {
        var frame: Color?
        var tabText: Color?
        var tabSelected: Color?
        var tabSelectedText: Color?
        var toolbar: Color?
        var toolbarText: Color?
        var accent: Color?
        var raw: [String: Any] = [:]

        static func == (a: Theme, b: Theme) -> Bool {
            NSDictionary(dictionary: a.raw).isEqual(to: b.raw)
        }

        init?(_ details: [String: Any]) {
            guard let colors = details["colors"] as? [String: Any], !colors.isEmpty else { return nil }
            raw = details
            func color(_ keys: String...) -> Color? {
                for key in keys { if let value = colors[key], let parsed = Self.parse(value) { return parsed } }
                return nil
            }
            frame = color("frame", "accentcolor")
            tabText = color("tab_background_text", "textcolor")
            tabSelected = color("tab_selected", "toolbar")
            tabSelectedText = color("tab_text", "toolbar_text", "bookmark_text")
            toolbar = color("toolbar")
            toolbarText = color("toolbar_text", "bookmark_text")
            accent = color("tab_line", "toolbar_field_highlight")
        }

        /// CSS colours as Firefox accepts them: #rgb, #rrggbb, #rrggbbaa, rgb()/rgba(), [r, g, b] and a few names.
        static func parse(_ value: Any) -> Color? {
            if let parts = value as? [Any], parts.count >= 3 {
                let numbers = parts.compactMap { ($0 as? NSNumber)?.doubleValue }
                guard numbers.count >= 3 else { return nil }
                return Color(.sRGB, red: numbers[0] / 255, green: numbers[1] / 255, blue: numbers[2] / 255,
                             opacity: numbers.count > 3 ? numbers[3] : 1)
            }
            guard var text = (value as? String)?.trimmingCharacters(in: .whitespaces).lowercased(), !text.isEmpty else { return nil }
            let names = ["black": "#000000", "white": "#ffffff", "red": "#ff0000", "green": "#008000", "blue": "#0000ff",
                         "gray": "#808080", "grey": "#808080", "transparent": "#00000000"]
            if let named = names[text] { text = named }
            if text.hasPrefix("#") {
                var hex = String(text.dropFirst())
                if hex.count == 3 || hex.count == 4 { hex = hex.map { "\($0)\($0)" }.joined() }
                guard hex.count == 6 || hex.count == 8, let number = UInt64(hex, radix: 16) else { return nil }
                let alpha = hex.count == 8 ? Double(number & 0xff) / 255 : 1
                let rgb = hex.count == 8 ? number >> 8 : number
                return Color(.sRGB, red: Double((rgb >> 16) & 0xff) / 255, green: Double((rgb >> 8) & 0xff) / 255,
                             blue: Double(rgb & 0xff) / 255, opacity: alpha)
            }
            if text.hasPrefix("rgb"), let open = text.firstIndex(of: "("), let close = text.lastIndex(of: ")"), open < close {
                let numbers = text[text.index(after: open)..<close].split(whereSeparator: { $0 == "," || $0 == " " || $0 == "/" })
                    .compactMap { Double($0.trimmingCharacters(in: CharacterSet(charactersIn: "%"))) }
                guard numbers.count >= 3 else { return nil }
                return Color(.sRGB, red: numbers[0] / 255, green: numbers[1] / 255, blue: numbers[2] / 255,
                             opacity: numbers.count > 3 ? (numbers[3] > 1 ? numbers[3] / 100 : numbers[3]) : 1)
            }
            return nil
        }
    }

    /// The theme on Saker's windows, and the extension it came from (one at a time, as in Firefox).
    private(set) var theme: Theme?
    @ObservationIgnored private var themeOwner: String?

    /// A static theme (the manifest's "theme" key) applies when its extension is turned on.
    func extensionLoaded(_ context: WKWebExtensionContext) {
        if let declared = context.webExtension.manifest["theme"] as? [String: Any], let parsed = Theme(declared) {
            theme = parsed
            themeOwner = context.uniqueIdentifier
        }
    }

    func themeCall(_ call: String, _ args: [Any], context: WKWebExtensionContext) throws -> Any {
        switch call {
        case "theme.update":
            // update(theme) or update(windowId, theme); Saker applies a theme to all its windows.
            let details = (args.last as? [String: Any]) ?? [:]
            guard let parsed = Theme(details) else { throw ExtensionServices.ServiceError(message: "The theme has no colours Saker can use") }
            theme = parsed
            themeOwner = context.uniqueIdentifier
            ExtensionServices.shared.broadcast("theme.onUpdated", [["theme": details]], permission: "theme")
            return NSNull()
        case "theme.reset":
            if themeOwner == context.uniqueIdentifier {
                theme = nil
                themeOwner = nil
                ExtensionServices.shared.broadcast("theme.onUpdated", [["theme": [String: Any]()]], permission: "theme")
            }
            return NSNull()
        case "theme.getCurrent":
            return theme?.raw ?? [:]
        default:
            throw ExtensionServices.ServiceError(message: "\(call) is not supported in Saker")
        }
    }
}

/// An extension's sidebar page beside the browser's pages, with its title and a close button.
struct ExtensionSidebarView: View {
    let sidebar: ExtensionSidebar
    let model: BrowserWindowModel

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(sidebar.title).font(.headline).lineLimit(1)
                Spacer()
                Button("Close Sidebar", systemImage: "xmark") { model.sidebar = nil }
                    .labelStyle(.iconOnly)
                    .buttonStyle(.borderless)
                    .help("Close Sidebar")
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            Divider()
            if let context = ExtensionManager.shared.contexts.first(where: { $0.uniqueIdentifier == sidebar.contextID }) {
                ExtensionPageView(url: sidebar.url, context: context, model: model)
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Sidebar: \(sidebar.title)")
    }
}

/// An extension page in a web view of the extension's own (with its extension APIs).
private struct ExtensionPageView: NSViewRepresentable {
    let url: URL
    let context: WKWebExtensionContext
    let model: BrowserWindowModel

    func makeCoordinator() -> SidebarNavigation { SidebarNavigation(base: context.baseURL, name: context.webExtension.displayName ?? "An extension", model: model) }

    func makeNSView(context representable: Context) -> WKWebView {
        let configuration = context.webViewConfiguration ?? WKWebViewConfiguration()
        let webView = WKWebView(frame: .zero, configuration: configuration)
        webView.navigationDelegate = representable.coordinator
        webView.load(URLRequest(url: url))
        return webView
    }

    func updateNSView(_ webView: WKWebView, context representable: Context) {
        if webView.url != url { webView.load(URLRequest(url: url)) }
    }
}

/// Where a sidebar's page may go: its own extension's pages stay, websites open in a tab, and a link for another app is
/// offered to the user only when clicked. Without this WebKit would hand such links straight to macOS.
final class SidebarNavigation: NSObject, WKNavigationDelegate {
    enum Decision: Equatable { case allow, cancel, tab, app }

    private let base: URL
    private let name: String
    private weak var model: BrowserWindowModel?

    init(base: URL, name: String, model: BrowserWindowModel) {
        self.base = base
        self.name = name
        self.model = model
    }

    /// `mainFrame` is nil for a link that asks for a new window.
    nonisolated static func decide(_ url: URL, mainFrame: Bool?, clicked: Bool, base: URL) -> Decision {
        let scheme = url.scheme?.lowercased() ?? ""
        let web = ["http", "https"].contains(scheme)
        if mainFrame == false, web || ["about", "data", "blob"].contains(scheme) { return .allow }
        if mainFrame != nil, ExtensionSurfaces.isOwnPage(url, base: base) || scheme == "about" { return .allow }
        if web { return mainFrame == true || clicked ? .tab : .cancel }
        return clicked && AddressResolver.externalAppURL(url.absoluteString) != nil ? .app : .cancel
    }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction) async -> WKNavigationActionPolicy {
        guard let url = action.request.url else { return .cancel }
        switch Self.decide(url, mainFrame: action.targetFrame?.isMainFrame, clicked: action.navigationType == .linkActivated, base: base) {
        case .allow: return .allow
        case .cancel: break
        case .tab: model?.open(url, select: true)
        case .app: model?.selectedTab?.confirmOpeningExternal(url, from: BrowserTab.plainText(name, limit: 60))
        }
        return .cancel
    }
}
