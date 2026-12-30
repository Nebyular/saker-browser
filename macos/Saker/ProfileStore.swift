import Foundation
import Observation

/// History, bookmarks and the saved session, kept as JSON files in the app's container
/// (Application Support/Saker). Writes are atomic and batched; a damaged file is set aside, never overwritten silently.
@MainActor @Observable
final class ProfileStore {
    /// The running profile's data. Saker runs one profile at a time (see ProfileCatalog).
    static let shared = {
        let directory = ProfileCatalog.directory(for: activeProfileID, in: defaultDirectory)
        if !SyncManager.isTesting { ProfileLock.takeOrQuit(directory) }
        return ProfileStore(directory: directory)
    }()

    /// The profile chosen when Saker started; switching profiles restarts Saker.
    nonisolated static let activeProfileID = ProfileCatalog.load(from: defaultDirectory).current

    /// Saker's folder: the first profile's data and the profile catalog.
    nonisolated static var defaultDirectory: URL {
        // Tests run inside the app: they get an empty profile of their own, never the user's.
        if SyncManager.isTesting {
            return FileManager.default.temporaryDirectory.appendingPathComponent("saker-tests-\(ProcessInfo.processInfo.processIdentifier)", isDirectory: true)
        }
        return FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Saker", isDirectory: true)
    }

    /// History is kept until cleared, up to this many visits (the oldest go first).
    static let historyLimit = 50_000
    /// Addresses and titles together, for history and for favourites: each file is written whole, and read at launch.
    static let byteLimit = 64 << 20

    private(set) var history: [HistoryRecord] = []
    private(set) var bookmarks: [BookmarkRecord] = []
    private(set) var readingList: [ReadingListRecord] = []
    var settings = BrowserSettings() {
        didSet {
            guard settings != oldValue else { return }
            if settings.historyRetentionDays != oldValue.historyRetentionDays { pruneHistory() }
            schedule(.settings)
        }
    }

    @ObservationIgnored let directory: URL
    /// Builds the current session from the open windows; set by the app.
    @ObservationIgnored var sessionProvider: (@MainActor () -> SessionSnapshot)?
    @ObservationIgnored private(set) var savedSession = SessionSnapshot()
    @ObservationIgnored private var restoredWindowsTaken = false
    @ObservationIgnored private var pending: Set<FileKind> = []
    @ObservationIgnored private var saveTask: Task<Void, Never>?
    @ObservationIgnored private var quitting = false

    /// Told when favourites, the Reading List or settings change here (not when sync applies a change), so Saker Sync
    /// can stamp and send them.
    @ObservationIgnored var syncObserver: (@MainActor () -> Void)?
    @ObservationIgnored private var applyingSync = false

    /// Asked before a timed save: Saker Sync saves its state along with changes it has just applied.
    @ObservationIgnored var saveObserver: (@MainActor () -> Void)?
    /// Files that were damaged, or aren't there, at launch: what they held is lost here, not deleted by the user.
    @ObservationIgnored private(set) var damaged: Set<FileKind> = []
    @ObservationIgnored private(set) var missing: Set<FileKind> = []

    /// What the user did to history here, for Saker Sync (spec 5.6). Not told when sync applies a change.
    enum HistoryChange: Equatable {
        case added
        case deleted(Set<UUID>)
        case cleared(after: Date, before: Date)
    }
    @ObservationIgnored var historyObserver: (@MainActor (HistoryChange) -> Void)?
    /// Told when the open windows or tabs change, for Saker Sync's open tabs.
    @ObservationIgnored var tabsObserver: (@MainActor () -> Void)?

    /// Remembered website permission answers.
    private(set) var permissions: [SitePermission] = []

    enum FileKind: String, CaseIterable { case history, bookmarks, readingList, session, settings, permissions }

    init(directory: URL) {
        self.directory = directory
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        history = load([HistoryRecord].self, .history) ?? []
        bookmarks = load([BookmarkRecord].self, .bookmarks) ?? []
        readingList = load([ReadingListRecord].self, .readingList) ?? []
        savedSession = load(SessionSnapshot.self, .session) ?? SessionSnapshot()
        settings = load(BrowserSettings.self, .settings) ?? BrowserSettings()
        permissions = load([SitePermission].self, .permissions) ?? []
        pruneHistory()
        // Icons of sites that sync or the history setting removed while an earlier version ran.
        scheduleIconPrune()
    }

    // MARK: History

    /// A page can load itself over and over, which must not push out the rest of history: the same address again within a
    /// minute is one visit, and a site adds this many in ten minutes at most.
    static let siteVisitLimit = 100

    @discardableResult
    func addVisit(url: URL, title: String) -> UUID? {
        guard let address = BrowsingDataRules.storable(url) else { return nil }
        let now = Date(), site = Self.site(of: url)
        var fromSite = 0
        for visit in history.reversed() {
            let age = now.timeIntervalSince(visit.visited)
            guard age < 600 else { break }
            if visit.url == address, (0..<60).contains(age) { return visit.id }
            if visit.url.contains(site) || visit.url.contains("["), let other = URL(string: visit.url), Self.site(of: other) == site { fromSite += 1 }
        }
        guard fromSite < Self.siteVisitLimit else { return nil }
        let record = HistoryRecord(url: address, title: BrowsingDataRules.title(title), visited: now)
        history.append(record)
        pruneHistory()
        schedule(.history)
        ExtensionDataServices.visited(record)
        historyObserver?(.added)
        return record.id
    }

    /// The end of a host's name, so that a site's many subdomains count together, or an IPv6 address's network.
    static func site(of url: URL) -> String {
        let host = (url.host() ?? "").lowercased()
        var address = in6_addr()
        if inet_pton(AF_INET6, host.trimmingCharacters(in: ["[", "]"]), &address) == 1 {
            return withUnsafeBytes(of: address) { "[" + $0.prefix(8).map { String(format: "%02x", $0) }.joined() }
        }
        return host.split(separator: ".").suffix(2).joined(separator: ".")
    }

    func updateVisitTitle(_ id: UUID, title: String) {
        let title = BrowsingDataRules.title(title)
        guard let index = history.lastIndex(where: { $0.id == id }), history[index].title != title else { return }
        history[index].title = title
        schedule(.history)
    }

    /// Newest first.
    func queryHistory(_ query: String) -> [HistoryRecord] {
        history.reversed().filter { BrowsingDataRules.matches(query, title: $0.title, url: $0.url) }
    }

    func deleteVisits(_ ids: Set<UUID>) {
        history.removeAll { ids.contains($0.id) }
        schedule(.history)
        historyObserver?(.deleted(ids))
        pruneSiteIcons()
    }

    func clearHistory() {
        history.removeAll()
        schedule(.history)
        historyObserver?(.cleared(after: Date(timeIntervalSince1970: 0), before: Date()))
        pruneSiteIcons()
        forgetClosedPages(since: .distantPast)
    }

    /// Removes visits made at or after `date`.
    func clearHistory(since date: Date) {
        history.removeAll { $0.visited >= date }
        schedule(.history)
        historyObserver?(.cleared(after: date, before: Date()))
        pruneSiteIcons()
        forgetClosedPages(since: date)
    }

    /// What else remembers visited pages goes with cleared history: recently closed tabs, the last closed windows, saved Back
    /// lists, and copies of unreadable files (see `load`). Tabs that are open stay. Closed tabs and Back lists have no dates, so
    /// they go whatever the time range.
    private func forgetClosedPages(since date: Date) {
        if self === ProfileStore.shared {
            for window in BrowserWindowModel.orderedOpenWindows() where !window.isPrivate {
                while !window.closedTabs.isEmpty { window.forgetClosedTab(at: 0) }
                for tab in window.tabs { tab.savesBackList = false }
            }
        }
        let remaining = Set(history.map(\.url))
        savedSession.windows = savedSession.windows.compactMap { window in
            var tabs = window.tabs.filter { remaining.contains($0.url) }
            for index in tabs.indices { tabs[index].state = nil }
            return tabs.isEmpty ? nil : .init(selected: min(max(window.selected, 0), tabs.count - 1), tabs: tabs, groups: window.groups)
        }
        schedule(.session)
        for file in (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? [] {
            let parts = file.lastPathComponent.components(separatedBy: ".damaged-")
            guard parts.count == 2, [FileKind.history, .session].map(\.rawValue).contains(parts[0]),
                  let aside = TimeInterval(parts[1].replacingOccurrences(of: ".json", with: "")), aside >= date.timeIntervalSince1970 - 1 else { continue }
            try? FileManager.default.removeItem(at: file)
        }
    }

    /// Sites removed from history take their icons with them (unless they are favourites or in the Reading List).
    private func pruneSiteIcons() {
        if self === ProfileStore.shared { SiteIcons.shared.pruneToProfile() }
    }

    @ObservationIgnored private var iconPrune: Task<Void, Never>?

    /// The same a little later, for changes that can come in quick succession: it reads every address in the profile.
    private func scheduleIconPrune() {
        guard iconPrune == nil, !SyncManager.isTesting else { return }
        iconPrune = Task { [weak self] in
            try? await Task.sleep(for: .seconds(60))
            self?.iconPrune = nil
            self?.pruneSiteIcons()
        }
    }

    /// Adds imported visits in date order, skipping ones already present and ones older than the retention period. Only the
    /// newest that fit are added: an import never pushes out what is there.
    func importHistory(_ visits: [BrowsingDataImport.Visit]) -> (added: Int, duplicates: Int, tooOld: Int) {
        var existing = Set(history.map { "\($0.url)\u{0}\(Int($0.visited.timeIntervalSince1970))" })
        let cutoff = settings.historyRetentionDays > 0
            ? Date().addingTimeInterval(-Double(settings.historyRetentionDays) * 86_400) : .distantPast
        var added: [HistoryRecord] = []
        var duplicates = 0, tooOld = 0
        for visit in visits {
            guard visit.visited >= cutoff else { tooOld += 1; continue }
            let key = "\(visit.url)\u{0}\(Int(visit.visited.timeIntervalSince1970))"
            guard !existing.contains(key) else { duplicates += 1; continue }
            existing.insert(key)
            added.append(HistoryRecord(url: visit.url, title: visit.title, visited: visit.visited))
        }
        let room = max(0, Self.historyLimit - history.count)
        if added.count > room { added = Array(added.sorted { $0.visited < $1.visited }.suffix(room)) }
        var bytes = (history + added).reduce(0) { $0 + $1.size }
        if bytes > Self.byteLimit {
            added.sort { $0.visited < $1.visited }
            added = Array(added.drop { visit in
                defer { bytes -= visit.size }
                return bytes > Self.byteLimit
            })
        }
        guard !added.isEmpty else { return (0, duplicates, tooOld) }
        history = (history + added).sorted { $0.visited < $1.visited }
        pruneHistory()
        schedule(.history)
        historyObserver?(.added)
        return (added.count, duplicates, tooOld)
    }

    /// Drops visits older than the retention period, and the oldest beyond the size limit.
    private func pruneHistory() {
        let before = history.count
        if settings.historyRetentionDays > 0 {
            let cutoff = Date().addingTimeInterval(-Double(settings.historyRetentionDays) * 86_400)
            if let first = history.first, first.visited < cutoff { history.removeAll { $0.visited < cutoff } }
        }
        if history.count > Self.historyLimit { history.removeFirst(history.count - Self.historyLimit) }
        var bytes = history.reduce(0) { $0 + $1.size }
        if bytes > Self.byteLimit {
            history = Array(history.drop { visit in
                defer { bytes -= visit.size }
                return bytes > Self.byteLimit
            })
        }
        if history.count != before {
            schedule(.history)
            scheduleIconPrune()
        }
    }

    /// For an import's message: how many there was no room for.
    static func leftOut(_ count: Int, limit: Int, of what: String) -> [String] {
        count > 0 ? ["\(count) left out: Saker keeps up to \(limit.formatted()) \(what)."] : []
    }

    // MARK: Bookmarks

    static let bookmarkLimit = 50_000

    func bookmark(for url: URL?) -> BookmarkRecord? {
        guard let url else { return nil }
        return bookmarks.first { $0.url == url.absoluteString }
    }

    var folders: [String] {
        Array(Set(bookmarks.map(\.folder).filter { !$0.isEmpty })).sorted { $0.localizedStandardCompare($1) == .orderedAscending }
    }

    /// Adds a bookmark, or updates the one with `id`. Returns its id. Nothing is saved for an address that is too long, or
    /// once there are `bookmarkLimit`.
    @discardableResult
    func saveBookmark(id: UUID? = nil, title: String, url: URL, folder: String) -> UUID {
        guard BrowsingDataRules.isRecordable(url) else { return id ?? UUID() }
        let title = title.trimmingCharacters(in: .whitespacesAndNewlines)
        let folder = folder.trimmingCharacters(in: .whitespacesAndNewlines)
        let record = BookmarkRecord(id: id ?? UUID(), title: title.isEmpty ? url.absoluteString : BrowsingDataRules.title(title),
                                    url: url.absoluteString, folder: BrowsingDataRules.folder(folder))
        let existing = bookmarks.firstIndex { $0.id == record.id }
        // One saved before there were limits can still be renamed or moved.
        guard record.url.utf8.count <= BrowsingDataRules.addressLimit || existing.map({ bookmarks[$0].url == record.url }) == true else { return record.id }
        if let existing { bookmarks[existing] = record } else if bookmarks.count < Self.bookmarkLimit,
            bookmarks.reduce(record.size, { $0 + $1.size }) <= Self.byteLimit { bookmarks.append(record) } else { return record.id }
        schedule(.bookmarks)
        return record.id
    }

    /// Adds imported bookmarks, skipping any already saved with the same address and folder.
    /// Returns how many were added and how many were duplicates.
    func importBookmarks(_ entries: [BookmarkHTML.Entry]) -> (added: Int, duplicates: Int) {
        var existing = Set(bookmarks.map { $0.url + "\u{0}" + $0.folder })
        var added = 0, duplicates = 0, bytes = bookmarks.reduce(0) { $0 + $1.size }
        for entry in entries {
            guard existing.insert(entry.url + "\u{0}" + entry.folder).inserted else { duplicates += 1; continue }
            let record = BookmarkRecord(title: entry.title.isEmpty ? entry.url : entry.title, url: entry.url, folder: entry.folder)
            guard bookmarks.count < Self.bookmarkLimit, bytes + record.size <= Self.byteLimit else { continue }
            bytes += record.size
            bookmarks.append(record)
            added += 1
        }
        if added > 0 { schedule(.bookmarks) }
        return (added, duplicates)
    }

    /// Moves a favourite before another (the favourites bar's drag to reorder), or to the end.
    func moveBookmark(_ id: UUID, before target: UUID?) {
        guard id != target, let from = bookmarks.firstIndex(where: { $0.id == id }) else { return }
        let record = bookmarks.remove(at: from)
        let to = target.flatMap { t in bookmarks.firstIndex { $0.id == t } } ?? bookmarks.endIndex
        bookmarks.insert(record, at: to)
        schedule(.bookmarks)
    }

    func removeBookmarks(_ ids: Set<UUID>) {
        bookmarks.removeAll { ids.contains($0.id) }
        schedule(.bookmarks)
        scheduleIconPrune()
    }

    // MARK: Reading List

    static let readingListLimit = 50_000

    func readingListEntry(for url: URL?) -> ReadingListRecord? {
        guard let url else { return nil }
        return readingList.first { $0.url == url.absoluteString }
    }

    /// Adds a page as unread, or updates the entry with `id`. A page already in the list is moved back to unread.
    @discardableResult
    func saveReadingListEntry(id: UUID? = nil, title: String, url: URL) -> Bool {
        guard BrowsingDataRules.isRecordable(url), url.absoluteString.utf8.count <= BrowsingDataRules.addressLimit else { return false }
        let cleanTitle = BrowsingDataRules.title(title.trimmingCharacters(in: .whitespacesAndNewlines))
        let name = cleanTitle.isEmpty ? url.absoluteString : cleanTitle
        if let id, let index = readingList.firstIndex(where: { $0.id == id }) {
            // Editing: the new address must not belong to another entry.
            guard !readingList.contains(where: { $0.url == url.absoluteString && $0.id != id }) else { return false }
            readingList[index].title = name
            readingList[index].url = url.absoluteString
        } else if let index = readingList.firstIndex(where: { $0.url == url.absoluteString }) {
            readingList[index].title = name
            readingList[index].isRead = false
        } else {
            guard readingList.count < Self.readingListLimit else { return false }
            readingList.append(ReadingListRecord(title: name, url: url.absoluteString))
        }
        schedule(.readingList)
        return true
    }

    func setReadingListRead(_ ids: Set<UUID>, read: Bool) {
        let now = Date()
        for index in readingList.indices where ids.contains(readingList[index].id) && readingList[index].isRead != read {
            readingList[index].isRead = read
            if read { readingList[index].lastRead = now }
        }
        schedule(.readingList)
    }

    func removeReadingListEntries(_ ids: Set<UUID>) {
        readingList.removeAll { ids.contains($0.id) }
        schedule(.readingList)
        scheduleIconPrune()
    }

    /// Newest first.
    func queryReadingList(_ query: String) -> [ReadingListRecord] {
        readingList.reversed().filter { BrowsingDataRules.matches(query, title: $0.title, url: $0.url) }
    }

    /// Adds imported pages as unread, skipping addresses already in the list.
    func importReadingList(_ entries: [BookmarkHTML.Entry], source: String) -> (added: Int, duplicates: Int) {
        var existing = Set(readingList.map(\.url))
        var added = 0, duplicates = 0
        for entry in entries {
            guard !existing.contains(entry.url) else { duplicates += 1; continue }
            guard readingList.count < Self.readingListLimit else { break }
            existing.insert(entry.url)
            readingList.append(ReadingListRecord(title: entry.title.isEmpty ? entry.url : entry.title, url: entry.url, source: source))
            added += 1
        }
        if added > 0 { schedule(.readingList) }
        return (added, duplicates)
    }

    func queryBookmarks(_ query: String) -> [BookmarkRecord] {
        bookmarks.filter { BrowsingDataRules.matches(query, title: $0.title, url: $0.url) || BrowsingDataRules.matches(query, title: $0.folder, url: "") }
            .sorted { ($0.folder, $0.title) < ($1.folder, $1.title) }
    }

    func completion(for text: String) -> AddressCompletion? {
        AddressCompletion.best(for: text, bookmarks: bookmarks, history: history)
    }

    func suggestions(for text: String) -> [Suggestion] {
        BrowsingDataRules.suggestions(for: text, bookmarks: bookmarks, history: history)
    }

    // MARK: Website permissions

    /// The remembered answer for a site, or else the setting for all sites (Settings › Websites); nil asks.
    func permission(_ kind: SitePermissionKind, for origin: String) -> Bool? {
        permissions.first { $0.origin == origin && $0.kind == kind && SitePermission.isWebsite(origin) }?.allowed ?? defaultPermission(kind)
    }

    func defaultPermission(_ kind: SitePermissionKind) -> Bool? {
        let value = settings.permissionDefaults[kind.rawValue]
        return kind == .popups ? value : (value == false ? false : nil)
    }

    func remember(_ kind: SitePermissionKind, for origin: String, allowed: Bool) {
        guard SitePermission.isWebsite(origin) else { return }
        permissions.removeAll { $0.origin == origin && $0.kind == kind }
        permissions.append(SitePermission(origin: origin, kind: kind, allowed: allowed))
        schedule(.permissions)
    }

    func forget(_ permission: SitePermission) {
        permissions.removeAll { $0 == permission }
        schedule(.permissions)
    }

    // MARK: Session

    /// The saved windows to restore at launch, handed out once.
    func takeRestoredSession() -> [SessionSnapshot.Window] {
        guard !restoredWindowsTaken else { return [] }
        restoredWindowsTaken = true
        return settings.restoreSession ? savedSession.windows : []
    }

    func sessionDidChange() {
        guard !quitting else { return }
        schedule(.session)
        tabsObserver?()
    }

    /// Saves everything now and ignores the window closing that follows when the app quits.
    /// The session to keep: the open windows, or, when none are open, the last ones that were. Closing the last
    /// window does not throw its tabs away; they come back next time, as on Windows, where closing the window quits.
    private func captureSession() {
        guard let provider = sessionProvider else { return }
        let snapshot = provider()
        if !snapshot.windows.isEmpty || savedSession.windows.isEmpty { savedSession = snapshot }
    }

    func prepareForQuit() {
        captureSession()
        quitting = true
        pending = Set(FileKind.allCases)
        flush()
        // From here on another Saker may have the profile, so this one writes nothing more.
        isFinished = true
    }

    @ObservationIgnored private var isFinished = false

    // MARK: Files

    private func url(for kind: FileKind) -> URL { directory.appendingPathComponent("\(kind.rawValue).json") }

    // MARK: Sync

    /// Applies changes from Saker Sync, saving them like any other change. Settings come first, so history is pruned
    /// with the synced retention.
    func applySynced(bookmarks: [BookmarkRecord], readingList: [ReadingListRecord], settings: BrowserSettings,
                     history: [HistoryRecord]? = nil) {
        applyingSync = true
        defer { applyingSync = false }
        scheduleIconPrune()
        if self.settings != settings { self.settings = settings }
        if let history, self.history != history {
            self.history = history
            pruneHistory()
            schedule(.history)
        }
        if self.bookmarks != bookmarks {
            self.bookmarks = bookmarks
            schedule(.bookmarks)
        }
        if self.readingList != readingList {
            self.readingList = Array(readingList.prefix(Self.readingListLimit))
            schedule(.readingList)
        }
    }

    private func schedule(_ kind: FileKind) {
        pending.insert(kind)
        if saveTask == nil {
            saveTask = Task { [weak self] in
                try? await Task.sleep(for: .milliseconds(500))
                self?.saveTask = nil
                self?.saveObserver?()
                self?.flush()
            }
        }
        // After noting what to save: sync has the profile written before its own state.
        if !applyingSync, kind == .bookmarks || kind == .readingList || kind == .settings { syncObserver?() }
    }

    /// False if something couldn't be written; it is tried again with the next change.
    @discardableResult
    func flush(only wanted: Set<FileKind> = Set(FileKind.allCases)) -> Bool {
        guard !isFinished else { return true }
        let kinds = pending.intersection(wanted)
        pending.subtract(kinds)
        for kind in kinds {
            let written = switch kind {
            case .history: write(history, kind)
            case .bookmarks: write(bookmarks, kind)
            case .readingList: write(readingList, kind)
            case .settings: write(settings, kind)
            case .permissions: write(permissions, kind)
            case .session: writeSession()
            }
            if !written { pending.insert(kind) }
        }
        return pending.isDisjoint(with: wanted)
    }

    private func writeSession() -> Bool {
        if !quitting { captureSession() }
        return write(savedSession, .session)
    }

    private func write<Value: Encodable>(_ value: Value, _ kind: FileKind) -> Bool {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        do {
            try encoder.encode(value).write(to: url(for: kind), options: [.atomic])
            return true
        } catch {
            browserLog.error("Saving \(kind.rawValue, privacy: .public) failed: \(error.localizedDescription, privacy: .public)")
            return false
        }
    }

    private func load<Value: Decodable>(_ type: Value.Type, _ kind: FileKind) -> Value? {
        let file = url(for: kind)
        guard let data = try? Data(contentsOf: file) else {
            // There, but not readable: treated as damaged, or an empty profile would look like deletions.
            if FileManager.default.fileExists(atPath: file.path) { damaged.insert(kind) } else { missing.insert(kind) }
            return nil
        }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        do {
            return try decoder.decode(type, from: data)
        } catch {
            damaged.insert(kind)
            // Keep the unreadable file for recovery instead of overwriting it on the next save.
            let aside = file.deletingPathExtension().appendingPathExtension("damaged-\(Int(Date().timeIntervalSince1970)).json")
            try? FileManager.default.moveItem(at: file, to: aside)
            browserLog.error("\(kind.rawValue, privacy: .public) file was unreadable and was set aside")
            return nil
        }
    }
}
