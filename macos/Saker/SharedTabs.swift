import Foundation

/// Pinned tabs and tab groups as Saker Sync shares them (spec 5.11 and 5.12): the same tabs on every device.
struct SharedTabsData: Codable, Equatable, Sendable {
    struct Group: Codable, Equatable, Sendable, Identifiable {
        var id: UUID
        var name: String
        var colour: String
    }

    struct Tab: Codable, Equatable, Sendable, Identifiable {
        var id: UUID
        var title: String
        var url: String
        var pinned: Bool
        var group: UUID?
        var colour: String?
    }

    /// Both in the order of the strip.
    var groups: [Group] = []
    var tabs: [Tab] = []
}

/// Keeps the pinned and grouped tabs of the open windows and the synced list in step, while sync is on. The list is
/// kept apart from the windows, so closing a window or quitting never looks like closing its tabs.
@MainActor final class SharedTabs {
    static let shared = SharedTabs()

    /// Nil while sync doesn't share tabs; tabs then belong to their windows alone.
    private(set) var data: SharedTabsData?
    /// Tabs the user unpinned or took out of a group, and didn't close: other devices keep them open too.
    private(set) var keptOpen: Set<UUID> = []
    /// Told when a tab was closed or taken out here; other changes come with the windows' own.
    var changed: () -> Void = {}
    /// What the account knows of a tab that isn't shared any more: nil if it never was, else whether it was kept open.
    var deleted: (UUID) -> Bool? = { _ in nil }
    /// The windows' tabs were read and changed the list since `takeChanges`.
    private var hasChanges = false
    private var applying = false

    /// Starts sharing. `saved` is the list as it was last; nil on the first use, when everything pinned or grouped here
    /// is new.
    func start(_ saved: SharedTabsData?) {
        guard data == nil else { return }
        if saved == nil { forgetIDs() }
        data = saved ?? SharedTabsData()
        place()
        collect()
    }

    /// Sync was turned off: the tabs stay where they are, as this device's own.
    func stop() {
        guard data != nil else { return }
        data = nil
        keptOpen = []
        forgetIDs()
    }

    private var windows: [BrowserWindowModel] { BrowserWindowModel.orderedOpenWindows().filter { !$0.isPrivate && !$0.isClosingWindow } }

    /// While a window asks its pages whether it may close, its tabs belong nowhere yet: nothing is read or placed until it has
    /// closed or stays.
    private var isWaiting: Bool { BrowserWindowModel.orderedOpenWindows().contains { !$0.isPrivate && $0.isClosingWindow } }

    /// Whether the list changed here since this was last asked.
    func takeChanges() -> Bool {
        defer { hasChanges = false }
        return hasChanges
    }

    private func forgetIDs() { for window in windows { for tab in window.tabs { tab.sharedID = nil } } }

    // MARK: What the user did here

    /// The user closed a shared tab (not its window).
    func closed(_ tab: BrowserTab) { remove(tab, kept: false) }

    /// The user unpinned a tab, or took it out of its group: it goes on as an ordinary one.
    func kept(_ tab: BrowserTab) { remove(tab, kept: true) }

    private func remove(_ tab: BrowserTab, kept: Bool) {
        guard !applying, let id = tab.sharedID else { return }
        tab.sharedID = nil
        guard var list = data, let index = list.tabs.firstIndex(where: { $0.id == id }) else { return }
        let group = list.tabs.remove(at: index).group
        if kept { keptOpen.insert(id) }
        if let group, !list.tabs.contains(where: { $0.group == group }) { list.groups.removeAll { $0.id == group } }
        data = list
        changed()
    }

    /// Reads the open windows' pinned and grouped tabs into the list. Returns whether it changed. Tabs that aren't in a
    /// window stay in the list.
    @discardableResult
    func collect() -> Bool {
        guard !applying, !isWaiting, let old = data else { return false }
        var groups: [[SharedTabsData.Group]] = [], tabs: [[SharedTabsData.Tab]] = []
        for window in windows {
            groups.append([])
            tabs.append([])
            for tab in window.tabs {
                let group = window.group(of: tab)
                guard tab.isPinned || group != nil else { continue }
                var known = tab.sharedID.flatMap { id in old.tabs.first { $0.id == id } }
                if tab.sharedID != nil, known == nil { tab.sharedID = nil }
                let page = tab.sharedPage
                if known == nil {
                    // Shared once it shows a page that can be.
                    guard let page else { continue }
                    let id = UUID()
                    tab.sharedID = id
                    known = .init(id: id, title: page.title, url: page.url, pinned: tab.isPinned)
                    tab.collectedURL = page.url
                } else if let page, page.url != tab.collectedURL {
                    // Only what changed here: an address from another device waits until the page here is left. Titles
                    // go with addresses, so a page that blinks its title isn't sent over and over.
                    known?.url = page.url
                    known?.title = page.title
                    tab.collectedURL = page.url
                }
                guard var item = known else { continue }
                item.pinned = tab.isPinned
                item.group = tab.isPinned ? nil : group?.id
                item.colour = tab.isPinned ? tab.pinColour : nil
                if let group, !groups.joined().contains(where: { $0.id == group.id }) {
                    groups[groups.count - 1].append(.init(id: group.id, name: SyncEngine.cleanText(group.name, max: 64) ?? "", colour: group.colour))
                }
                tabs[tabs.count - 1].append(item)
            }
        }
        // Each window orders only its own tabs. The order between windows stays as it is in the list: two devices with the
        // tabs in different windows would otherwise reorder them for each other again and again.
        let merged = Self.merge(old.tabs, with: tabs)
        let list = SharedTabsData(groups: Self.merge(old.groups, with: groups).filter { group in merged.contains { $0.group == group.id } }, tabs: merged)
        guard list != old else { return false }
        data = list
        hasChanges = true
        return true
    }

    /// `old` with each window's items put in the places its items had there; new ones follow the one before them.
    nonisolated static func merge<Item: Identifiable>(_ old: [Item], with windows: [[Item]]) -> [Item] {
        var result = old
        for window in windows {
            let places = result.indices.filter { index in window.contains { $0.id == result[index].id } }
            let known = window.filter { item in old.contains { $0.id == item.id } }
            for (place, item) in zip(places, known) { result[place] = item }
            for (index, item) in window.enumerated() where !result.contains(where: { $0.id == item.id }) {
                if index > 0, let before = result.firstIndex(where: { $0.id == window[index - 1].id }) { result.insert(item, at: before + 1) }
                else if let after = window.dropFirst(index + 1).lazy.compactMap({ next in result.firstIndex { $0.id == next.id } }).first { result.insert(item, at: after) }
                else { result.append(item) }
            }
        }
        return result
    }

    // MARK: What another device did

    /// Takes the merged list and makes the windows match. `closed` are tabs closed on another device; others that are
    /// gone from the list stay open as ordinary tabs.
    func apply(_ list: SharedTabsData, closed: Set<UUID>) {
        guard data != nil, list != data || !closed.isEmpty else { return }
        data = list
        keptOpen.subtract(list.tabs.map(\.id))
        place(closed: closed)
    }

    /// Makes the windows match the list: also after a window closed (its tabs move to another one) or opened. `closed` is nil
    /// unless another device's changes are being applied.
    func place(closed changes: Set<UUID>? = nil) {
        guard let list = data, !applying, !isWaiting else { return }
        let windows = windows
        guard !windows.isEmpty else { return }
        applying = true
        defer { applying = false }
        let closed = changes ?? []
        let wanted = Dictionary(list.tabs.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
        var open: [UUID: (BrowserTab, BrowserWindowModel)] = [:], loose: [(BrowserTab, BrowserWindowModel)] = []
        for window in windows {
            for tab in window.tabs {
                guard let id = tab.sharedID else { continue }
                if wanted[id] != nil, open[id] == nil { open[id] = (tab, window) } else { loose.append((tab, window)) }
            }
        }
        // The same tab on two devices before they synced has one id now.
        for item in list.tabs where open[item.id] == nil {
            guard let index = loose.firstIndex(where: { $0.0.collectedURL == item.url && $0.0.isPinned == item.pinned && !closed.contains($0.0.sharedID!) }) else { continue }
            let found = loose.remove(at: index)
            found.0.sharedID = item.id
            open[item.id] = found
        }
        for (tab, window) in loose {
            guard let id = tab.sharedID else { continue }
            let gone = deleted(id)
            // A restored window's pinned tab that the list doesn't have, and the account never had, is new. One closed on
            // another device meanwhile is gone.
            if changes == nil, wanted[id] == nil, gone == nil { tab.sharedID = nil; continue }
            release(tab, in: window, close: closed.contains(id) || (wanted[id] == nil && gone == false))
        }

        let home = windows.first { $0 === BrowserWindowModel.lastActive } ?? windows[0]
        for item in list.tabs {
            let group = item.group.flatMap { id in list.groups.first { $0.id == id } }
            var target = open[item.id]
            if target == nil {
                let window = group.flatMap { group in windows.first { $0.groups.contains { $0.id == group.id } } } ?? home
                target = (window.addShared(item), window)
                open[item.id] = target
            }
            guard let (tab, window) = target else { continue }
            if let group, let index = window.groups.firstIndex(where: { $0.id == group.id }) {
                if window.groups[index].name != group.name { window.groups[index].name = group.name }
                if window.groups[index].colour != group.colour { window.groups[index].colour = group.colour }
            } else if let group {
                window.groups.append(TabGroup(id: group.id, name: group.name, colour: group.colour))
            }
            if tab.isPinned != item.pinned { tab.isPinned = item.pinned }
            if tab.groupID != group?.id { tab.groupID = group?.id }
            if tab.pinColour != item.colour { tab.pinColour = item.colour }
            tab.showShared(item)
        }
        for window in windows {
            window.order(like: list.tabs.compactMap { open[$0.id]?.1 === window ? open[$0.id]?.0 : nil })
            window.arrange()
            window.sessionDidChange()
        }
    }

    /// A tab no longer shared: closed when another device closed it and nothing is lost by it, else an ordinary tab.
    private func release(_ tab: BrowserTab, in window: BrowserWindowModel, close: Bool) {
        tab.sharedID = nil
        tab.isPinned = false
        tab.groupID = nil
        tab.pinColour = nil
        guard close else { return }
        Task {
            if await tab.canCloseQuietly(), window.tabs.count > 1 { window.close(tab) }
        }
    }
}

extension BrowserTab {
    /// The address and title Saker Sync shares for this tab: only a page that has loaded, at an address that syncs.
    var sharedPage: (title: String, url: String)? {
        if let deferred { return SyncEngine.validURL(deferred.url) ? (deferred.title, deferred.url) : nil }
        guard !isLoading, failure == nil, remote == nil, let url, SyncEngine.validURL(url.absoluteString) else { return nil }
        return (title, url.absoluteString)
    }

    /// Shows a shared tab's address when it changed on another device, if the page here isn't loaded or can be put to
    /// sleep without losing anything. Nothing is loaded until the user selects the tab.
    func showShared(_ item: SharedTabsData.Tab) {
        let current = deferred?.url ?? url?.absoluteString
        guard current != item.url, collectedURL != item.url else { return }
        if deferred != nil { replaceSleeping(url: item.url, title: item.title); return }
        Task {
            guard await canCloseQuietly(), sharedID == item.id, SharedTabs.shared.data?.tabs.first(where: { $0.id == item.id })?.url == item.url else { return }
            sleep()
            replaceSleeping(url: item.url, title: item.title)
        }
    }
}
