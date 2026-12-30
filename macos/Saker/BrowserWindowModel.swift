import AppKit
import Observation
import WebKit

/// The tabs of one browser window.
@MainActor @Observable
final class BrowserWindowModel: NSObject {
    private(set) var tabs: [BrowserTab] = [] {
        didSet { sessionDidChange() }
    }
    /// Tab groups with tabs in this window; `arrange()` keeps their tabs together.
    var groups: [TabGroup] = []
    /// The group whose editor is open.
    var editedGroup: UUID?
    /// The window's tabs are being closed with it: they aren't tabs the user closed for good.
    @ObservationIgnored private(set) var isClosingWindow = false
    var selectedTabID: BrowserTab.ID? {
        didSet {
            let now = Date()
            let previous = tabs.first { $0.id == oldValue }
            if selectedTabID != oldValue { forgetReturn() }
            previous?.lastUsed = now
            selectedTab?.lastUsed = now
            if let id = selectedTab?.groupID { updateGroup(id) { $0.collapsed = false } }
            selectedTab?.loadIfDeferred()
            selectedTab?.answerWaitingDialogs(onScreen: true)
            if announced, let tab = selectedTab, tab !== previous {
                ExtensionManager.shared.controller.didActivateTab(tab, previousActiveTab: previous)
            }
            sessionDidChange()
        }
    }
    /// Incremented to ask the window to focus its address bar.
    private(set) var addressFocusRequest = 0
    /// Recently closed tabs of this window, newest last, kept in memory only (as on Windows).
    private(set) var closedTabs: [(tab: SessionSnapshot.Tab, index: Int)] = []
    static let closedTabLimit = 10
    /// The tab Back just closed, for Forward (see `TabReturn.swift`).
    var tabReturn: TabReturn?

    /// An extension's sidebar beside the pages (see `ExtensionSurfaces`).
    var sidebar: ExtensionSidebar?

    @ObservationIgnored weak var window: NSWindow? {
        didSet { if let window, window !== oldValue { attach(to: window) } }
    }
    @ObservationIgnored private var isClosed = false
    @ObservationIgnored private var windowObservers: [any NSObjectProtocol] = []
    /// Order in which windows were opened, so the session lists them the same way.
    @ObservationIgnored private let serial: Int
    /// The first window of a launch shows first-launch setup.
    var isFirstWindow: Bool { serial == 0 }
    @ObservationIgnored private static var nextSerial = 0

    /// Windows that are open, for key handling outside SwiftUI (Control-Tab) and for the session.
    @ObservationIgnored static let open = NSHashTable<BrowserWindowModel>.weakObjects()
    /// The browser window used last, for pages opened from the History and Bookmarks windows.
    @ObservationIgnored static weak var lastActive: BrowserWindowModel?
    /// Addresses waiting for the next new browser window (opened from History or Bookmarks with no window open).
    @ObservationIgnored static var pendingAddresses: [URL] = []
    /// Links waiting for the next private window (Open Link in Private Window).
    @ObservationIgnored static var pendingPrivateAddresses: [URL] = []

    /// Opens a link in a new window: a private one when asked, or when the link comes from a private window, so a
    /// link never moves from private browsing to ordinary browsing.
    static func openInNewWindow(_ url: URL, isPrivate: Bool) {
        guard ["http", "https"].contains(url.scheme?.lowercased() ?? "") else { return }
        if isPrivate {
            pendingPrivateAddresses.append(url)
            openPrivateWindow?()
        } else {
            pendingAddresses.append(url)
            openBrowserWindow?()
        }
    }
    /// The same for a tab WebKit has already started, in an ordinary window.
    static func openInNewWindow(_ tab: BrowserTab) {
        pendingTabs.append(tab)
        openBrowserWindow?()
    }
    @ObservationIgnored private static var pendingTabs: [BrowserTab] = []
    /// Opens a new browser window; set by the first window, for open requests that arrive with none open.
    @ObservationIgnored static var openBrowserWindow: (@MainActor () -> Void)?
    /// Opens a new private window; set by the first window, for the Dock menu.
    @ObservationIgnored static var openPrivateWindow: (@MainActor () -> Void)?

    /// Opens web links and files sent by other apps (Saker as the default browser, Finder's Open With…).
    /// SwiftUI delivers each one to a browser window (making one if none is open); a private window passes it on to
    /// the most recent ordinary window, or a new one.
    static func handleOpen(_ urls: [URL], in receiver: BrowserWindowModel? = nil) {
        let accepted = urls.filter { $0.isFileURL || BrowsingDataRules.isRecordable($0) || RemoteAddress($0) != nil }
        guard !accepted.isEmpty else { return }
        let target = receiver.flatMap { $0.isPrivate ? nil : $0 } ?? lastActive
        if let model = target, open.contains(model) || model === receiver, !model.isPrivate {
            for url in accepted { url.isFileURL ? model.openFile(url) : model.open(url, select: true) }
            model.window?.makeKeyAndOrderFront(nil)
            NSApp.activate()
        } else {
            pendingAddresses.append(contentsOf: accepted)
            openBrowserWindow?()
        }
    }

    static func forKeyWindow() -> BrowserWindowModel? {
        guard let key = NSApp.keyWindow else { return nil }
        return open.allObjects.first { $0.window === key }
    }

    /// Private windows keep cookies and website data in memory only, discarded when the window closes,
    /// and record no history or session.
    let isPrivate: Bool
    /// In a private window, "Remember for this site" lasts only as long as the window.
    @ObservationIgnored var privatePermissions: [String: Bool] = [:]
    @ObservationIgnored private let dataStore: WKWebsiteDataStore

    /// A window with saved tabs, or with one new tab.
    init(restoring saved: SessionSnapshot.Window? = nil, isPrivate: Bool = false) {
        serial = Self.nextSerial
        Self.nextSerial += 1
        self.isPrivate = isPrivate
        dataStore = isPrivate ? .nonPersistent() : ActiveProfile.shared.websiteDataStore
        super.init()
        if let saved, !saved.tabs.isEmpty, !isPrivate {
            for savedTab in saved.tabs { append(BrowserTab(restoring: savedTab, configuration: makeConfiguration()), at: tabs.endIndex) }
            // After the tabs: a group without tabs is dropped.
            groups = (saved.groups ?? []).filter { TabColour.valid($0.colour) != nil }
            arrange()
            selectedTabID = tabs[min(max(saved.selected, 0), tabs.count - 1)].id
        } else if isPrivate, !Self.pendingPrivateAddresses.isEmpty {
            for address in Self.pendingPrivateAddresses { open(address, select: true) }
            Self.pendingPrivateAddresses.removeAll()
        } else if !Self.pendingTabs.isEmpty, !isPrivate {
            for tab in Self.pendingTabs { append(tab, at: tabs.endIndex) }
            Self.pendingTabs.removeAll()
            selectedTabID = tabs.last?.id
        } else if Self.pendingAddresses.isEmpty || isPrivate {
            newTab(opening: ProfileStore.shared.settings.newWindowsOpenWith)
        }
        // Links and files from other apps (or from History and Bookmarks) that arrived with no window open.
        if !isPrivate {
            for address in Self.pendingAddresses { address.isFileURL ? openFile(address) : open(address, select: true) }
            Self.pendingAddresses.removeAll()
        }
        // Property observers do not run during init, so load the selected restored tab here.
        selectedTab?.loadIfDeferred()
        startSleepingUnusedTabs()
    }

    nonisolated static let lowPowerSleepMinutes = 5

    /// Minutes before an unused tab sleeps, or nil when the setting is Never (which Low Power Mode keeps).
    nonisolated static func sleepAfterMinutes(setting: Int, lowPower: Bool) -> Int? {
        guard setting > 0 else { return nil }
        return lowPower ? min(setting, lowPowerSleepMinutes) : setting
    }

    /// Every minute, background tabs unused for longer than the Settings period are put to sleep. In Low Power Mode
    /// the period is at most 5 minutes. The check may run up to 15 seconds late, so macOS can group its wake-ups.
    private func startSleepingUnusedTabs() {
        Task { [weak self] in
            while true {
                try? await Task.sleep(for: .seconds(60), tolerance: .seconds(15))
                guard let self, !self.isClosed else { return }
                guard let minutes = Self.sleepAfterMinutes(setting: ProfileStore.shared.settings.sleepTabsAfterMinutes,
                                                           lowPower: ProcessInfo.processInfo.isLowPowerModeEnabled) else { continue }
                let cutoff = Date().addingTimeInterval(-Double(minutes) * 60)
                for tab in self.tabs where tab.lastUsed < cutoff {
                    if await tab.canSleep() { tab.sleep() }
                }
            }
        }
    }

    /// The tab menu's Sleep Tab: only for a tab that is allowed to sleep now.
    func sleepTab(_ tab: BrowserTab) {
        Task { if await tab.canSleep() { tab.sleep() } }
    }

    var selectedTab: BrowserTab? {
        tabs.first { $0.id == selectedTabID }
    }

    private func makeConfiguration() -> WKWebViewConfiguration {
        let configuration = BrowserTab.makeConfiguration()
        configuration.websiteDataStore = dataStore
        return configuration
    }

    /// A tab using this window's website data (its own, in a private window).
    func makeTab() -> BrowserTab {
        BrowserTab(configuration: makeConfiguration())
    }

    func newTab(opening choice: BrowserSettings.PageChoice = ProfileStore.shared.settings.newTabsOpenWith) {
        let tab = makeTab()
        tab.cameFrom = selectedTab
        append(tab, at: tabs.endIndex)
        selectedTabID = tab.id
        switch choice {
        case .homePage where ProfileStore.shared.settings.homeURL != nil:
            let home = ProfileStore.shared.settings.homeURL!
            ExtensionManager.shared.afterStart { [weak tab] in tab?.loadForUser(home) }
            return
        case .blankPage:
            tab.showsBlank = true
        default:
            break
        }
        focusAddressBar()
    }

    /// Adds a tab for a local file at the end of the strip and selects it.
    func newTabFromFile(_ tab: BrowserTab) {
        append(tab, at: tabs.endIndex)
        selectedTabID = tab.id
    }

    /// Opens an address in a new tab at the end of the strip.
    func open(_ url: URL, select: Bool) {
        let tab = makeTab()
        tab.cameFrom = selectedTab
        ExtensionManager.shared.afterStart { [weak tab] in tab?.loadForUser(url) }
        append(tab, at: tabs.endIndex)
        if select { selectedTabID = tab.id }
    }

    /// A tab opened from a link or script in `opener`: placed after it and any tabs it already opened.
    func insert(_ tab: BrowserTab, after opener: BrowserTab, select: Bool = true) {
        var index = tabs.firstIndex { $0 === opener }.map { $0 + 1 } ?? tabs.endIndex
        while index < tabs.endIndex, tabs[index].opener === opener { index += 1 }
        index = max(index, pinnedCount)
        tab.opener = opener
        tab.cameFrom = opener
        // A page opened from a grouped tab belongs with it.
        tab.groupID = opener.groupID
        append(tab, at: index)
        if select { selectedTabID = tab.id }
    }

    private func append(_ tab: BrowserTab, at index: Int) {
        forgetReturn()
        tab.window = self
        tabs.insert(tab, at: index)
        if !groups.isEmpty { arrange() }
        if announced { ExtensionManager.shared.controller.didOpenTab(tab) }
    }

    /// A tab opened by an extension (tabs.create, an options page).
    func insertFromExtension(_ tab: BrowserTab, at index: Int, select: Bool) {
        let position = min(max(index, pinnedCount), tabs.count)
        append(tab, at: position)
        if select { selectedTabID = tab.id }
    }

    /// An extension's page going to a website: WebKit cannot show websites in a web view made for extension pages, so
    /// the site opens in an ordinary tab in the page's place, as it would in the same tab in other browsers.
    func replaceExtensionPage(_ tab: BrowserTab, with url: URL) {
        guard let index = tabs.firstIndex(where: { $0 === tab }) else { return }
        let replacement = makeTab()
        replacement.webView.load(URLRequest(url: url))
        append(replacement, at: index + 1)
        if tab.id == selectedTabID { selectedTabID = replacement.id }
        close(tab)
    }

    /// A fresh tab with the start page in this one's place.
    func replaceWithStartPage(_ tab: BrowserTab) {
        guard let index = tabs.firstIndex(where: { $0 === tab }) else { return }
        let replacement = makeTab()
        append(replacement, at: index + 1)
        if tab.id == selectedTabID { selectedTabID = replacement.id }
        close(tab)
        focusAddressBar()
    }

    /// Whether extensions have been told about this window yet (they are told when it opens on screen).
    @ObservationIgnored private var announced = false

    func select(_ tab: BrowserTab) {
        selectedTabID = tab.id
    }

    /// Closes a tab and selects its neighbour; closing the last tab closes the window.
    func close(_ tab: BrowserTab) {
        guard let index = tabs.firstIndex(where: { $0 === tab }) else { return }
        forgetReturn()
        if let saved = tab.sessionTab() {
            closedTabs.append((saved, index))
            if closedTabs.count > Self.closedTabLimit { closedTabs.removeFirst() }
        }
        if !isClosingWindow { SharedTabs.shared.closed(tab) }
        let wasSelected = tab.id == selectedTabID
        tabs.remove(at: index)
        if !groups.isEmpty { arrange() }
        if announced { ExtensionManager.shared.controller.didCloseTab(tab, windowIsClosing: tabs.isEmpty) }
        tab.window = nil
        tab.endPage()
        if tabs.isEmpty {
            selectedTabID = nil
            window?.close()
            return
        }
        if wasSelected {
            // The neighbour, passing over tabs folded away in a collapsed group.
            let next = tabs[min(index, tabs.count - 1)...].first { group(of: $0)?.collapsed != true } ?? visibleTabs.last
            selectedTabID = (next ?? tabs[min(index, tabs.count - 1)]).id
        }
    }

    func closeSelectedTab() {
        if let tab = selectedTab { requestClose(tab) }
    }

    /// Closes a tab the user chose to close, first letting its page ask "Leave this page?" if it has unsaved changes,
    /// as on Windows. WebKit closes the tab through `webViewDidClose` when the page agrees; a page that does not answer
    /// in time is closed anyway.
    func requestClose(_ tab: BrowserTab) {
        Task { await askToClose(tab) }
    }

    /// Lets the tab's page answer "Leave this page?" and closes the tab if it may. Returns whether it closed.
    @discardableResult
    func askToClose(_ tab: BrowserTab) async -> Bool {
        guard tabs.contains(where: { $0 === tab }), !tab.isClosing else { return false }
        guard !tab.isAsleep, PageLeaving.canAskBeforeClosing, !PageLeaving.tryClose(tab.webView) else {
            close(tab)
            return true
        }
        let leave = await withCheckedContinuation { continuation in
            tab.closeAnswer = { continuation.resume(returning: $0) }
            Task { @MainActor [weak tab] in
                try? await Task.sleep(for: PageLeaving.answerTimeout)
                if let tab, !tab.isAskingToLeave { tab.answerClose(true) }
            }
        }
        if leave { close(tab) }
        return leave
    }

    /// Closes the window after asking each tab's page in turn, as Windows does; the first "Stay" keeps the window
    /// open with the tabs not yet closed.
    func requestCloseWindow() {
        // Once: a second close would find its tabs busy, take the window as staying, and count the rest as closed by hand.
        guard !isClosingWindow, !isClosed else { return }
        isClosingWindow = true
        Task {
            for tab in tabs { guard await askToClose(tab) else { break } }
            // If the window stays, shared tabs closed just now come back.
            isClosingWindow = false
            if !isClosed { SharedTabs.shared.place() }
        }
    }

    @objc private func closeButtonPressed(_ sender: Any?) { requestCloseWindow() }

    /// Brings back the most recently closed tab, with its back and forward history, where it was.
    func reopenClosedTab() {
        guard !closedTabs.isEmpty else { return }
        reopenClosedTab(at: closedTabs.count - 1)
    }

    /// For extensions (sessions.forgetClosedTab).
    func forgetClosedTab(at position: Int) {
        guard closedTabs.indices.contains(position) else { return }
        forgetReturn()
        closedTabs.remove(at: position)
    }

    /// Brings back a closed tab by its place in `closedTabs` (extensions' sessions.restore).
    func reopenClosedTab(at position: Int) {
        guard closedTabs.indices.contains(position) else { return }
        let (saved, index) = closedTabs.remove(at: position)
        let tab = BrowserTab(restoring: saved, configuration: makeConfiguration())
        tab.sharedID = nil
        let bounds = tab.isPinned ? 0...pinnedCount : pinnedCount...tabs.count
        append(tab, at: min(max(index, bounds.lowerBound), bounds.upperBound))
        selectedTabID = tab.id
    }

    // MARK: Tab management

    private var pinnedCount: Int { tabs.prefix { $0.isPinned }.count }

    /// Pinned tabs move to the end of the pinned group; unpinned ones to the start of the rest.
    func setPinned(_ tab: BrowserTab, _ pinned: Bool) {
        guard let index = tabs.firstIndex(where: { $0 === tab }), tab.isPinned != pinned else { return }
        if !pinned { SharedTabs.shared.kept(tab) }
        tabs.remove(at: index)
        tab.isPinned = pinned
        tab.groupID = nil
        tab.pinColour = nil
        if !groups.isEmpty { arrange() }
        tabs.insert(tab, at: pinnedCount)
    }

    /// Opens a copy of the tab, with its back and forward history, right after it.
    func duplicate(_ tab: BrowserTab) {
        guard let saved = tab.sessionTab(), let index = tabs.firstIndex(where: { $0 === tab }) else { return }
        let copy = BrowserTab(restoring: saved, configuration: makeConfiguration())
        copy.isPinned = tab.isPinned
        copy.sharedID = nil
        append(copy, at: index + 1)
        selectedTabID = copy.id
    }

    func closeOtherTabs(than keep: BrowserTab) {
        for tab in tabs where tab !== keep && !tab.isPinned { requestClose(tab) }
    }

    func closeTabs(rightOf tab: BrowserTab) {
        guard let index = tabs.firstIndex(where: { $0 === tab }) else { return }
        for other in tabs[(index + 1)...] where !other.isPinned { requestClose(other) }
    }

    /// Whether dropping a tab on one side of `target` would change anything. Pinned tabs stay among the pinned ones.
    func canMove(_ id: BrowserTab.ID, beside target: BrowserTab, after: Bool) -> Bool {
        guard let from = tabs.firstIndex(where: { $0.id == id }), let to = tabs.firstIndex(where: { $0 === target }),
              from != to, tabs[from].isPinned == target.isPinned else { return false }
        return tabs[from].groupID != target.groupID || from != (after ? to + 1 : to - 1)
    }

    /// Moves a dragged tab to one side of `target`, keeping pinned tabs first.
    func move(_ id: BrowserTab.ID, beside target: BrowserTab, after: Bool) {
        guard canMove(id, beside: target, after: after), let from = tabs.firstIndex(where: { $0.id == id }) else { return }
        var order = tabs
        let tab = order.remove(at: from)
        order.insert(tab, at: order.firstIndex { $0 === target }! + (after ? 1 : 0))
        // Dropped on a grouped tab it joins the group; dropped elsewhere it leaves its own.
        if tab.groupID != nil, target.groupID == nil { SharedTabs.shared.kept(tab) }
        tab.groupID = target.groupID
        setOrder(order)
        arrange()
        if announced { ExtensionManager.shared.controller.didMoveTab(tab, from: from, in: self) }
    }

    func setOrder(_ order: [BrowserTab]) { tabs = order }

    /// Adds a tab from another device, not loaded until the user selects it.
    func addShared(_ item: SharedTabsData.Tab) -> BrowserTab {
        let tab = BrowserTab(restoring: .init(url: item.url, title: item.title, pinned: item.pinned, shared: item.id), configuration: makeConfiguration())
        append(tab, at: item.pinned ? pinnedCount : tabs.endIndex)
        return tab
    }

    /// Puts shared tabs in the synced order: pinned tabs, the tabs of each group, and groups among each other. Other tabs
    /// stay where they are.
    func order(like shared: [BrowserTab]) {
        let rank = Dictionary(shared.enumerated().map { ($0.element.id, $0.offset) }, uniquingKeysWith: { a, _ in a })
        func sorted(_ list: [BrowserTab]) -> [BrowserTab] {
            list.enumerated().sorted { (rank[$0.element.id] ?? .max, $0.offset) < (rank[$1.element.id] ?? .max, $1.offset) }.map(\.element)
        }
        let first = Dictionary(shared.enumerated().compactMap { entry in entry.element.groupID.map { ($0, entry.offset) } }, uniquingKeysWith: min)
        var shown: [UUID] = []
        for tab in tabs { if let id = tab.groupID, !shown.contains(id) { shown.append(id) } }
        var next = shown.sorted { (first[$0] ?? .max) < (first[$1] ?? .max) }[...]
        var order = sorted(tabs.filter(\.isPinned)), placed: Set<UUID> = []
        for tab in tabs where !tab.isPinned {
            guard let id = tab.groupID else { order.append(tab); continue }
            guard placed.insert(id).inserted, let group = next.popFirst() else { continue }
            order += sorted(tabs.filter { $0.groupID == group && !$0.isPinned })
        }
        if order.map(\.id) != tabs.map(\.id), order.count == tabs.count { tabs = order }
    }

    /// Open browser windows in the order they were opened.
    static func orderedOpenWindows() -> [BrowserWindowModel] {
        open.allObjects.filter { !$0.isClosed }.sorted { $0.serial < $1.serial }
    }

    func selectNextTab() { step(1) }
    func selectPreviousTab() { step(-1) }

    private func step(_ offset: Int) {
        let tabs = visibleTabs
        guard let index = tabs.firstIndex(where: { $0.id == selectedTabID }), tabs.count > 1 else { return }
        selectedTabID = tabs[(index + offset + tabs.count) % tabs.count].id
    }

    /// ⌘1–⌘8 pick that tab; ⌘9 picks the last one.
    func selectTab(number: Int) {
        let tabs = visibleTabs
        guard !tabs.isEmpty else { return }
        if number == 9 { selectedTabID = tabs[tabs.count - 1].id; return }
        if tabs.indices.contains(number - 1) { selectedTabID = tabs[number - 1].id }
    }

    func focusAddressBar() {
        addressFocusRequest += 1
    }

    /// The bookmark being added or edited in this window's sheet.
    var bookmarkDraft: BookmarkDraft?
    /// Setup was opened from the Saker menu.
    var showsSetup = false
    /// Toolbar popovers, open from their buttons or the View menu (for keyboard and VoiceOver users).
    var showsDownloads = false
    /// Counts files that flew to the Downloads button, which bounces for each.
    var downloadLandings = 0
    var showsConnectionInfo = false
    var searchingTabs = false
    /// The tab being dragged along the strip, and where it would land if let go now.
    var draggedTab: BrowserTab.ID?
    var tabDrop: TabDrop?

    var canBookmark: Bool { BrowsingDataRules.isRecordable(selectedTab?.url) && selectedTab?.isDeferred == false }

    /// ⌘D and the star: adds the page to Favourites at once and shows its editor by the star (name, folder,
    /// Remove), as Chrome and Edge do; a page already there opens its editor.
    func bookmarkCurrentPage() {
        guard canBookmark, let tab = selectedTab, let url = tab.url else { return }
        if let existing = ProfileStore.shared.bookmark(for: url) {
            bookmarkDraft = BookmarkDraft(existing: existing.id, title: existing.title, url: url, folder: existing.folder)
        } else {
            let id = ProfileStore.shared.saveBookmark(title: tab.title, url: url, folder: "")
            let saved = ProfileStore.shared.bookmarks.first { $0.id == id }
            bookmarkDraft = BookmarkDraft(existing: id, isNew: true, title: saved?.title ?? tab.title, url: url, folder: "")
        }
    }

    /// ⇧⌘D: saves the page to the Reading List as unread (a page already there becomes unread again).
    func addCurrentPageToReadingList() {
        guard canBookmark, let tab = selectedTab, let url = tab.url else { return }
        ProfileStore.shared.saveReadingListEntry(title: tab.title, url: url)
    }

    // MARK: Window and session

    private func attach(to window: NSWindow) {
        Self.open.add(self)
        // The close button asks pages with unsaved changes first.
        window.standardWindowButton(.closeButton)?.target = self
        window.standardWindowButton(.closeButton)?.action = #selector(closeButtonPressed(_:))
        Self.lastActive = self
        windowObservers.forEach(NotificationCenter.default.removeObserver)
        windowObservers = [
            NotificationCenter.default.addObserver(forName: NSWindow.didBecomeKeyNotification, object: window, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated {
                    BrowserWindowModel.lastActive = self
                    if let self, self.announced { ExtensionManager.shared.controller.didFocusWindow(self) }
                }
            },
            NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: window, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.windowWillClose() }
            },
        ]
        if !announced {
            announced = true
            let controller = ExtensionManager.shared.controller
            controller.didOpenWindow(self)
            for tab in tabs { controller.didOpenTab(tab) }
            if let tab = selectedTab { controller.didActivateTab(tab, previousActiveTab: nil) }
            controller.didFocusWindow(self)
        }
        sessionDidChange()
        if !isPrivate { SharedTabs.shared.place() }
    }

    private func windowWillClose() {
        if announced {
            let controller = ExtensionManager.shared.controller
            for tab in tabs { controller.didCloseTab(tab, windowIsClosing: true) }
            controller.didCloseWindow(self)
        }
        isClosed = true
        Self.open.remove(self)
        for tab in tabs { tab.endPage() }
        if isPrivate { DownloadManager.shared.privateWindowClosed(self); SourceWindow.close(for: self) }
        windowObservers.forEach(NotificationCenter.default.removeObserver)
        windowObservers = []
        ProfileStore.shared.sessionDidChange()
        // Its pinned tabs and groups move to another open window, or wait for the next one.
        if !isPrivate { Task { SharedTabs.shared.place() } }
    }

    func sessionDidChange() {
        ProfileStore.shared.sessionDidChange()
    }

    /// This window's tabs for the session file, or nil if it has nothing worth restoring.
    func sessionWindow() -> SessionSnapshot.Window? {
        guard !isClosed, !isPrivate else { return nil }
        var saved: [SessionSnapshot.Tab] = []
        var selected = 0
        for tab in tabs {
            guard let entry = tab.sessionTab() else { continue }
            if tab.id == selectedTabID { selected = saved.count }
            saved.append(entry)
        }
        return saved.isEmpty ? nil : SessionSnapshot.Window(selected: selected, tabs: saved, groups: groups.isEmpty ? nil : groups)
    }

    /// All open browser windows, in the order they were opened.
    static func currentSession() -> SessionSnapshot {
        SessionSnapshot(windows: open.allObjects.sorted { $0.serial < $1.serial }.compactMap { $0.sessionWindow() })
    }
}
