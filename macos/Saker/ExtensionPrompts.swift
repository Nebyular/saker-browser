import AppKit
import WebKit

/// Questions an extension can bring up by itself (more access, a save panel, removing itself). Each is a sheet on one
/// window, so Settings and the other windows stay usable; an extension has one open at a time, and after a refusal it
/// must wait, longer each time.
@MainActor
final class ExtensionPrompts {
    static let shared = ExtensionPrompts()

    enum Kind {
        case access, removal, file

        /// Seconds to wait after the `count`th refusal in a row. Short at first for files: cancelling a save and trying
        /// again is ordinary.
        func wait(after count: Int) -> TimeInterval { min(3600, (self == .file ? 5 : 60) * pow(2, Double(max(0, count - 1)))) }
    }

    private struct Key: Hashable { let id: String; let kind: Kind }
    private var refusals: [Key: (count: Int, until: Date)] = [:]
    private var asking: Set<String> = []
    private var waiting: [String: [CheckedContinuation<Void, Never>]] = [:]
    static let waitingLimit = 20
    var now: () -> Date = { Date() }

    private func mayAsk(_ key: Key) -> Bool { refusals[key].map { $0.until <= now() } ?? true }

    /// Runs `question` when it is the extension's turn. Nil when the user refused (`question` returned nil), or refused
    /// a moment ago, so it isn't asked.
    func ask<Answer: Sendable>(_ kind: Kind, by id: String, _ question: @MainActor () async -> Answer?) async -> Answer? {
        let key = Key(id: id, kind: kind)
        guard mayAsk(key), waiting[id, default: []].count < Self.waitingLimit else { return nil }
        // The turn is handed straight to the next in line, so nothing slips in between.
        if !asking.insert(id).inserted { await withCheckedContinuation { waiting[id, default: []].append($0) } }
        defer {
            if waiting[id, default: []].isEmpty {
                asking.remove(id)
                waiting[id] = nil
            } else {
                waiting[id]?.removeFirst().resume()
            }
        }
        // Refused while this one waited.
        guard mayAsk(key) else { return nil }
        if let answer = await question() {
            refusals[key] = nil
            return answer
        }
        let count = (refusals[key]?.count ?? 0) + 1
        refusals[key] = (count, now().addingTimeInterval(kind.wait(after: count)))
        return nil
    }

    /// Shows `alert` on `host`. Its first button gives something away: it is never the default, and stays off for a
    /// second so a click or key press meant for the page can't land on it. A window that closes counts as a refusal.
    static func confirm(_ alert: NSAlert, on host: NSWindow) async -> Bool {
        alert.buttons[0].keyEquivalent = ""
        alert.buttons[1].keyEquivalent = "\r"
        alert.holdBack(alert.buttons[0])
        let sheet = alert.window
        return await whileOpen(host, cancel: { [weak host] in host?.endSheet(sheet, returnCode: .cancel) }) {
            await alert.beginSheetModal(for: host) == .alertFirstButtonReturn
        }
    }

    /// Runs a sheet, cancelling it if its window closes, so the extension's turn always ends.
    static func whileOpen<Answer: Sendable>(_ host: NSWindow, cancel: @escaping @MainActor () -> Void, _ sheet: @MainActor () async -> Answer) async -> Answer {
        let closing = NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: host, queue: .main) { _ in
            MainActor.assumeIsolated { cancel() }
        }
        defer { NotificationCenter.default.removeObserver(closing) }
        return await sheet()
    }
}

/// When the user last used an extension: its button, menu item, shortcut, or one of its own pages. Calls Firefox
/// allows only from a click (opening the sidebar, opening a download) go by this, never by what the extension says.
@MainActor
final class ExtensionGestures {
    static let shared = ExtensionGestures()
    static let lifetime: TimeInterval = 5

    private var last: [String: Date] = [:]
    private var monitor: Any?
    private var menuObserver: (any NSObjectProtocol)?
    /// The extensions' items in the page menu on screen.
    private var menuItems: [(item: ObjectIdentifier, id: String)] = []

    func note(_ id: String, at time: Date = Date()) { last[id] = time }

    func isRecent(_ id: String, now: Date = Date()) -> Bool {
        last[id].map { (0...Self.lifetime).contains(now.timeIntervalSince($0)) } ?? false
    }

    /// Watches clicks and key presses in extensions' own pages (popups, sidebars, tabs).
    func watch() {
        guard monitor == nil else { return }
        monitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .keyDown]) { incoming in
            nonisolated(unsafe) let event = incoming
            MainActor.assumeIsolated {
                let target = event.type == .keyDown ? event.window?.firstResponder as? NSView : event.window?.contentView.flatMap { view in
                    view.hitTest(view.superview?.convert(event.locationInWindow, from: nil) ?? event.locationInWindow)
                }
                if let id = Self.owner(of: target) { ExtensionGestures.shared.note(id) }
            }
            return incoming
        }
        menuObserver = NotificationCenter.default.addObserver(forName: NSMenu.didSendActionNotification, object: nil, queue: nil) { notification in
            nonisolated(unsafe) let item = notification.userInfo?["MenuItem"] as? NSMenuItem
            MainActor.assumeIsolated { ExtensionGestures.shared.chose(item) }
        }
    }

    /// The extension whose page `view` is in.
    private static func owner(of view: NSView?) -> String? {
        var view = view
        while let current = view {
            if let page = (current as? WKWebView)?.url {
                return ExtensionManager.shared.contexts.first { ExtensionSurfaces.isOwnPage(page, base: $0.baseURL) }?.uniqueIdentifier
            }
            view = current.superview
        }
        return nil
    }

    func showing(_ items: [(item: NSMenuItem, id: String)]) { menuItems = items.map { (ObjectIdentifier($0.item), $0.id) } }

    private func chose(_ item: NSMenuItem?) {
        var item = item
        while let current = item {
            if let match = menuItems.first(where: { $0.item == ObjectIdentifier(current) }) { return note(match.id) }
            item = current.parent
        }
    }
}

/// At most `limit` calls a minute for each extension.
struct ExtensionRate {
    let limit: Int
    private var counts: [String: (started: Date, calls: Int)] = [:]

    init(limit: Int) { self.limit = limit }

    mutating func allows(_ id: String, now: Date = Date()) -> Bool {
        var count = counts[id] ?? (now, 0)
        if now.timeIntervalSince(count.started) >= 60 { count = (now, 0) }
        count.calls += 1
        counts[id] = count
        return count.calls <= limit
    }
}

enum ExtensionName {
    /// An extension's name (or keyword) as Saker shows it: one short line, with nothing that could pass for Saker's own
    /// words around it (line breaks, hidden or direction characters, the quotes Saker puts around names).
    static func clean(_ name: String, limit: Int = 60) -> String {
        var scalars = String.UnicodeScalarView()
        for scalar in name.unicodeScalars.prefix(4096) {
            switch scalar.properties.generalCategory {
            case .control, .lineSeparator, .paragraphSeparator, .spaceSeparator: scalars.append(" ")
            case .format, .privateUse, .surrogate, .unassigned: continue
            default: scalars.append("“”„‟«»\"".unicodeScalars.contains(scalar) ? "'" : scalar)
            }
        }
        let line = String(scalars).split(separator: " ").joined(separator: " ")
        // Counted in scalars too, since one character can carry any number of marks.
        let short = String(String.UnicodeScalarView(line.prefix(limit).unicodeScalars.prefix(limit * 2)))
        return short.isEmpty ? "Extension" : short.count < line.count ? short + "…" : short
    }
}

extension WKWebExtension {
    var shownName: String { ExtensionName.clean(displayName ?? "") }
}
