import AppKit
import Observation
import WebKit

/// One download in the list.
@MainActor @Observable
final class DownloadItem: Identifiable {
    enum State: Equatable {
        case downloading
        case paused
        case completed
        case cancelled
        case failed(String)
    }

    let id: UUID
    /// The number extensions know this download by (downloads API), unique while Saker runs.
    let extensionID: Int
    @ObservationIgnored private static var nextExtensionID = 1
    let started: Date
    let sourceURL: URL?
    private(set) var filename: String
    private(set) var destination: URL?
    fileprivate(set) var state = State.downloading {
        didSet {
            guard state != oldValue else { return }
            if state != .downloading { speed = 0 }
            ExtensionServices.shared.downloadChanged(self, from: oldValue)
            manager?.listChanged()
        }
    }
    fileprivate(set) var receivedBytes: Int64 = 0
    fileprivate(set) var expectedBytes: Int64 = -1
    /// Bytes a second, smoothed.
    fileprivate(set) var speed = 0.0
    /// The server can send the rest of the file later, so the download can pause without starting again.
    fileprivate(set) var canPause = false
    @ObservationIgnored private var lastSample: (time: Date, bytes: Int64)?

    /// The list this download is in. (Not `DownloadManager.shared`: the list is still being made while its saved downloads are read.)
    @ObservationIgnored fileprivate(set) weak var manager: DownloadManager?
    @ObservationIgnored fileprivate var download: WKDownload?
    @ObservationIgnored fileprivate var resume: DownloadResume?
    /// The rest of the file, while it arrives after a pause: a file of its own, and where it belongs.
    @ObservationIgnored fileprivate var part: (file: URL, offset: Int64)?
    @ObservationIgnored fileprivate weak var webView: WKWebView?
    @ObservationIgnored fileprivate var progressObservation: NSKeyValueObservation?
    /// A file on an FTP or SFTP server: how to fetch it (from an offset), and the running transfer.
    typealias RemoteFetch = @Sendable (_ destination: URL, _ offset: Int64, _ progress: @escaping @Sendable (Int64, Int64) -> Void) async throws -> Void
    @ObservationIgnored fileprivate var remoteFetch: RemoteFetch?
    @ObservationIgnored fileprivate var remoteTask: Task<Void, Never>?

    /// The page the download started from, for the quarantine record.
    let pageURL: URL?

    /// A download from a private window: listed only in that window and dropped when it closes, reported only to
    /// extensions allowed in private windows (as `incognito`), and given no "Where from".
    let isPrivate: Bool
    /// The private window the download came from; nil for other downloads, and once that window is gone.
    @ObservationIgnored private(set) weak var privateWindow: BrowserWindowModel?

    fileprivate init(download: WKDownload, webView: WKWebView?) {
        id = UUID()
        started = Date()
        extensionID = Self.takeExtensionID()
        pageURL = webView?.url
        // Private if its tab's window is private or its web view keeps no website data; a private download whose
        // window cannot be found is listed nowhere.
        let window = (webView as? SakerWebView)?.tab?.window
        isPrivate = window?.isPrivate == true || webView?.configuration.websiteDataStore.isPersistent == false
        privateWindow = isPrivate ? window : nil
        sourceURL = download.originalRequest?.url
        filename = download.originalRequest?.url?.lastPathComponent ?? "download"
        self.webView = webView
        attach(download)
    }

    /// A file an extension saved directly (see `ExtensionServices`): already complete.
    init(savedFile: URL, source: URL?, privateWindow: BrowserWindowModel? = nil) {
        id = UUID()
        started = Date()
        extensionID = Self.takeExtensionID()
        pageURL = nil
        isPrivate = privateWindow != nil
        self.privateWindow = privateWindow
        sourceURL = source
        filename = savedFile.lastPathComponent
        destination = savedFile
        state = .completed
        if let size = (try? savedFile.resourceValues(forKeys: [.fileSizeKey]))?.fileSize {
            receivedBytes = Int64(size)
            expectedBytes = Int64(size)
        }
    }

    /// A file on an FTP or SFTP server.
    fileprivate init(remote source: URL, filename: String, size: Int64?, privateWindow: BrowserWindowModel?, fetch: @escaping RemoteFetch) {
        id = UUID()
        started = Date()
        extensionID = Self.takeExtensionID()
        pageURL = nil
        isPrivate = privateWindow != nil
        self.privateWindow = privateWindow
        sourceURL = source
        self.filename = filename
        expectedBytes = size ?? -1
        canPause = true
        remoteFetch = fetch
    }

    /// A download from the saved list.
    fileprivate init(record: DownloadRecord, resume: DownloadResume?, part: (file: URL, offset: Int64)?) {
        id = record.id
        started = record.started
        extensionID = Self.takeExtensionID()
        pageURL = record.page
        isPrivate = false
        sourceURL = record.source
        filename = record.filename
        destination = record.path.map { URL(fileURLWithPath: $0) }
        receivedBytes = record.received
        expectedBytes = record.expected
        self.resume = resume
        self.part = part
        if resume != nil, record.state != .completed {
            // What is on disk counts, not what was last written down.
            receivedBytes = part.map { $0.offset + (DownloadResume.size(of: $0.file) ?? 0) } ?? destination.flatMap(DownloadResume.size) ?? 0
        }
        switch record.state {
        case .completed: state = .completed
        case .cancelled: state = .cancelled
        // Also after a crash: what had arrived is still good.
        case .paused where resume != nil, .downloading where resume != nil: state = .paused
        case .failed: state = .failed(record.message ?? "The download did not finish.")
        case .paused, .downloading: state = .failed("Saker closed before this download finished.")
        }
    }

    fileprivate var record: DownloadRecord {
        var message: String?
        let kind: DownloadRecord.State
        switch state {
        case .downloading: kind = .downloading
        case .paused: kind = .paused
        case .completed: kind = .completed
        case .cancelled: kind = .cancelled
        case .failed(let reason): kind = .failed; message = reason
        }
        return DownloadRecord(id: id, started: started, source: Self.recordable(sourceURL), page: Self.recordable(pageURL), filename: filename,
                              path: destination?.path, state: kind, message: message, received: receivedBytes, expected: expectedBytes)
    }

    /// Only web and server addresses are saved, never data: or blob: ones (which hold the file itself) or sign-in details.
    private static func recordable(_ url: URL?) -> URL? {
        guard let url, ["http", "https", "ftp", "ftps", "sftp"].contains(url.scheme?.lowercased() ?? ""), url.password == nil,
              url.absoluteString.utf8.count <= 16_384 else { return nil }
        return url
    }

    private static func takeExtensionID() -> Int {
        defer { nextExtensionID += 1 }
        return nextExtensionID
    }

    fileprivate func attach(_ download: WKDownload) {
        self.download = download
        transferStarts()
        state = .downloading
        progressObservation = download.progress.observe(\.completedUnitCount, options: [.initial, .new]) { [weak self] progress, _ in
            let received = progress.completedUnitCount, expected = progress.totalUnitCount
            Task { @MainActor in
                guard let self else { return }
                let before = self.part?.offset ?? 0
                self.progressed(to: before + received, of: expected > 0 ? before + expected : self.resume?.total ?? -1)
            }
        }
    }

    fileprivate func progressed(to received: Int64, of expected: Int64) {
        receivedBytes = received
        expectedBytes = expected
        guard state == .downloading else { return }
        let now = Date()
        // A resumed download jumps from nothing to where it stopped; that is not its speed.
        guard let last = lastSample, last.bytes > 0, received >= last.bytes else { lastSample = (now, received); return }
        let elapsed = now.timeIntervalSince(last.time)
        guard elapsed >= 0.5 else { return }
        let current = Double(received - last.bytes) / elapsed
        speed = speed == 0 ? current : speed * 0.7 + current * 0.3
        lastSample = (now, received)
    }

    fileprivate func transferStarts() { lastSample = nil; speed = 0 }

    /// Seconds left at the current speed.
    var timeLeft: TimeInterval? {
        guard state == .downloading, speed > 1, expectedBytes > receivedBytes else { return nil }
        return Double(expectedBytes - receivedBytes) / speed
    }

    /// The finished file is gone from the Downloads folder (Saker cannot tell for other folders after a restart).
    var isMissing: Bool {
        guard state == .completed, let destination,
              let folder = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first,
              destination.path.hasPrefix(folder.path + "/") else { return false }
        return !FileManager.default.fileExists(atPath: destination.path)
    }

    /// Whether Saker can move the finished file to the Trash.
    var canDeleteFile: Bool {
        guard state == .completed, let destination else { return false }
        // isDeletableFile alone also accepts a file that is gone.
        return FileManager.default.fileExists(atPath: destination.path) && FileManager.default.isDeletableFile(atPath: destination.path)
    }

    fileprivate func setDestination(_ url: URL) {
        destination = url
        filename = url.lastPathComponent
    }

    /// Deletes the incomplete file of a download that cannot be resumed, so no partial file is left in Downloads.
    fileprivate func removePartialFile() {
        guard state != .completed, let destination else { return }
        try? FileManager.default.removeItem(at: destination)
    }

    /// Whether the downloads list of `window` shows this download: every window shows ordinary downloads; a private
    /// download shows only in its own private window.
    func isListed(in window: BrowserWindowModel?) -> Bool {
        !isPrivate || (window != nil && privateWindow === window)
    }

    var fraction: Double? {
        expectedBytes > 0 ? min(1, Double(receivedBytes) / Double(expectedBytes)) : nil
    }
}

/// One entry of the saved downloads list. Private windows' downloads are never saved.
struct DownloadRecord: Codable, Equatable {
    enum State: String, Codable { case downloading, paused, completed, cancelled, failed }
    var id: UUID
    var started: Date
    var source: URL?
    var page: URL?
    var filename: String
    var path: String?
    var state: State
    var message: String?
    var received: Int64
    var expected: Int64
}

/// The profile's downloads, shared by all windows. Files go straight to the Downloads folder, as on Windows. The list is
/// kept between launches (downloads.json); a paused download also keeps what is needed to go on after a restart (see `DownloadResume`).
@MainActor @Observable
final class DownloadManager: NSObject, WKDownloadDelegate {
    static let shared = DownloadManager(directory: SyncManager.isTesting ? nil : ProfileStore.shared.directory,
                                        keepDays: SyncManager.isTesting ? 0 : ProfileStore.shared.settings.historyRetentionDays)
    static let listLimit = 1000

    private(set) var items: [DownloadItem] = [] {
        didSet {
            for item in items where item.manager == nil { item.manager = self }
            listChanged()
        }
    }
    @ObservationIgnored private let directory: URL?
    @ObservationIgnored private var saveTask: Task<Void, Never>?

    /// Where files go: the Downloads folder, or another one in tests.
    @ObservationIgnored private let folder: URL?

    init(directory: URL?, keepDays: Int = 0, folder: URL? = nil) {
        self.directory = directory
        self.folder = folder
        super.init()
        guard let directory else { return }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: directory.appendingPathComponent("downloads.json")),
              let records = try? decoder.decode([DownloadRecord].self, from: data) else { return }
        // The list is a record of browsing too, so it follows the history setting.
        let cutoff = keepDays > 0 ? Date().addingTimeInterval(-Double(keepDays) * 86_400) : .distantPast
        items = records.filter { $0.started >= cutoff }.map { record in
            DownloadItem(record: record, resume: resumeFile(record.id).flatMap { try? JSONDecoder().decode(DownloadResume.self, from: Data(contentsOf: $0)) },
                         part: savedPart(record.id))
        }
        // Resume data no longer in the list.
        let kept = Set(items.map { $0.id.uuidString })
        for file in (try? FileManager.default.contentsOfDirectory(at: resumeFolder!, includingPropertiesForKeys: nil)) ?? []
        where !kept.contains(String(file.lastPathComponent.prefix(36))) { try? FileManager.default.removeItem(at: file) }
    }

    // MARK: Saving

    private var resumeFolder: URL? { directory?.appendingPathComponent("download-resume", isDirectory: true) }
    private func resumeFile(_ id: UUID) -> URL? { resumeFolder?.appendingPathComponent(id.uuidString + ".resume") }

    fileprivate func listChanged() {
        guard directory != nil, saveTask == nil else { return }
        saveTask = Task { [weak self] in
            try? await Task.sleep(for: .milliseconds(500))
            self?.save()
        }
    }

    func save() {
        saveTask?.cancel()
        saveTask = nil
        guard let directory else { return }
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        let records = items.filter { !$0.isPrivate }.prefix(Self.listLimit).map(\.record)
        do {
            try encoder.encode(records).write(to: directory.appendingPathComponent("downloads.json"), options: .atomic)
        } catch {
            browserLog.error("Saving downloads failed: \(error.localizedDescription, privacy: .public)")
        }
    }

    /// The address can hold a sign-in token, so this stays in Saker's container and goes when the download ends.
    private func setResume(_ resume: DownloadResume?, for item: DownloadItem) {
        item.resume = resume
        guard !item.isPrivate, let folder = resumeFolder, let file = resumeFile(item.id) else { return }
        guard let resume else { try? FileManager.default.removeItem(at: file); return }
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try? JSONEncoder().encode(resume).write(to: file, options: .atomic)
    }

    /// Where the rest of a file goes until it is joined on; its name says where it belongs.
    private func partFile(for item: DownloadItem, at offset: Int64) -> URL {
        let folder = item.isPrivate ? nil : resumeFolder
        if let folder { try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true) }
        let file = (folder ?? FileManager.default.temporaryDirectory).appendingPathComponent("\(item.id.uuidString).\(offset).part")
        try? FileManager.default.removeItem(at: file)
        return file
    }

    private func savedPart(_ id: UUID) -> (file: URL, offset: Int64)? {
        guard let folder = resumeFolder else { return nil }
        for file in (try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? []
        where file.pathExtension == "part" && file.lastPathComponent.hasPrefix(id.uuidString + ".") {
            if let offset = Int64(file.deletingPathExtension().pathExtension), offset >= 0 { return (file, offset) }
        }
        return nil
    }

    /// Joins what arrived since the last pause to the file.
    private func joinPart(of item: DownloadItem) async {
        guard let part = item.part, let destination = item.destination else { return }
        do {
            try await DownloadResume.join(part.file, at: part.offset, into: destination)
        } catch {
            browserLog.error("Joining a download failed: \(error.localizedDescription, privacy: .public)")
            try? FileManager.default.removeItem(at: part.file)
        }
        item.part = nil
    }

    private func discardUnfinished(_ item: DownloadItem) {
        if let part = item.part { try? FileManager.default.removeItem(at: part.file) }
        item.part = nil
        item.removePartialFile()
        setResume(nil, for: item)
    }

    // MARK: Quitting

    /// Downloads that would be lost if Saker quit now: private ones, and those the server cannot continue.
    var lostByQuitting: Int { items.filter { $0.state == .downloading && ($0.isPrivate || !$0.canPause || $0.remoteFetch != nil) }.count }
    var hasActive: Bool { items.contains { $0.state == .downloading } }

    /// Pauses what can go on after a restart, waiting a few seconds at most.
    func pauseForQuit() async {
        let active = items.filter { $0.state == .downloading && !$0.isPrivate && $0.canPause && $0.download != nil }
        active.forEach(pause)
        let deadline = Date().addingTimeInterval(4)
        while active.contains(where: { $0.state == .downloading }), Date() < deadline { try? await Task.sleep(for: .milliseconds(50)) }
        items.forEach { $0.remoteTask?.cancel() }
        save()
    }

    /// The downloads `window` lists (private downloads only in their own window).
    func items(in window: BrowserWindowModel?) -> [DownloadItem] { items.filter { $0.isListed(in: window) } }

    func activeCount(in window: BrowserWindowModel?) -> Int { items(in: window).filter { $0.state == .downloading }.count }

    /// A private window is closing: its downloads leave the list (their files stay; one still downloading finishes
    /// unlisted), along with any private download whose window is already gone.
    func privateWindowClosed(_ window: BrowserWindowModel) {
        let leaving = items.filter { $0.isPrivate && ($0.privateWindow == nil || $0.privateWindow === window) }
        unlisted = (unlisted + leaving).filter { $0.state == .downloading && $0.destination != nil }
        items.removeAll { item in leaving.contains { $0 === item } }
    }

    @discardableResult
    func track(_ download: WKDownload, from webView: WKWebView?) -> DownloadItem {
        download.delegate = self
        let item = DownloadItem(download: download, webView: webView)
        items.insert(item, at: 0)
        ExtensionServices.shared.downloadCreated(item)
        return item
    }

    /// Lists a file an extension saved straight to disk.
    @discardableResult
    func addSaved(_ file: URL, from source: String?, privateWindow: BrowserWindowModel? = nil) -> DownloadItem {
        if privateWindow == nil { Self.recordSource(file, source: source.flatMap(URL.init(string:)), page: nil) }
        let item = DownloadItem(savedFile: file, source: source.flatMap(URL.init(string:)), privateWindow: privateWindow)
        items.insert(item, at: 0)
        ExtensionServices.shared.downloadCreated(item)
        return item
    }

    /// Removes downloads from the list (their files stay), for extensions' downloads.erase and browsingData.
    func forget(where shouldForget: (DownloadItem) -> Bool) {
        for item in items where item.state != .downloading && shouldForget(item) {
            // An unfinished file is no use once its download is forgotten.
            if item.resume != nil || item.remoteFetch != nil { discardUnfinished(item) }
        }
        items.removeAll { $0.state != .downloading && shouldForget($0) }
    }

    /// Private downloads still finishing after their window closed.
    @ObservationIgnored private var unlisted: [DownloadItem] = []

    private func item(for download: WKDownload) -> DownloadItem? {
        (items + unlisted).first { $0.download === download }
    }

    // MARK: Actions

    func cancel(_ item: DownloadItem) { stop(item, as: .cancelled) }

    /// Stops for now, keeping what has arrived. Only for downloads whose server can continue them.
    func pause(_ item: DownloadItem) {
        guard item.canPause else { return }
        stop(item, as: .paused)
    }

    private func stop(_ item: DownloadItem, as state: DownloadItem.State) {
        if state == .cancelled, item.state == .paused { item.state = .cancelled; return }
        guard item.state == .downloading else { return }
        if item.remoteFetch != nil {
            item.state = state
            item.remoteTask?.cancel()
            return
        }
        guard let download = item.download else { return }
        Task {
            _ = await download.cancel()
            // It may have finished meanwhile.
            guard item.state == .downloading, item.download === download else { return }
            item.download = nil
            await joinPart(of: item)
            if item.resume == nil { discardUnfinished(item) }
            item.state = item.resume == nil && state == .paused ? .failed("This server can't continue downloads, so it starts again.") : state
        }
    }

    static let cannotRetry = "The download could not be retried. Download this file again from its webpage."

    /// Goes on from where the download stopped when possible, otherwise starts it again from its address.
    func retry(_ item: DownloadItem) {
        guard item.state != .downloading, item.state != .completed else { return }
        if item.remoteFetch != nil { runRemote(item); return }
        if let source = item.sourceURL, RemoteAddress(source) != nil {
            item.state = .failed("Open this file's folder again to download it.")
            return
        }
        // A private download is retried only in its own web view, and an ordinary one never in a private window's.
        let ordinary = ([BrowserWindowModel.forKeyWindow(), BrowserWindowModel.lastActive].compactMap { $0 } + BrowserWindowModel.orderedOpenWindows().reversed())
            .first { !$0.isPrivate }?.selectedTab?.webView
        guard let webView = item.webView ?? (item.isPrivate ? nil : ordinary) else {
            if !item.isPrivate, item.resume != nil || item.sourceURL != nil {
                // Nothing is lost: it goes on once a window is open.
                BrowserWindowModel.openBrowserWindow?()
            } else {
                item.state = .failed(Self.cannotRetry)
            }
            return
        }
        // Followed from WebKit's own callback: after an `await`, a quick answer could come before there is a delegate.
        let follow: @MainActor (WKDownload) -> Void = { [self] in
            $0.delegate = self
            item.attach($0)
        }
        item.state = .downloading
        Task {
            await joinPart(of: item)
            if let resume = item.resume, let has = item.destination.flatMap(DownloadResume.size), has > 0, has <= resume.total {
                if has == resume.total { finish(item); return }
                item.part = (partFile(for: item, at: has), has)
                webView.startDownload(using: resume.request(from: has), completionHandler: follow)
            } else if let url = item.sourceURL {
                discardUnfinished(item)
                webView.startDownload(using: URLRequest(url: url), completionHandler: follow)
            } else {
                item.state = .failed(Self.cannotRetry)
            }
        }
    }

    /// Progress over the downloads whose size is known.
    static func fraction(of items: [DownloadItem]) -> Double {
        let known = items.filter { $0.expectedBytes > 0 }, all = known.reduce(0.0) { $0 + Double($1.expectedBytes) }
        return all > 0 ? min(1, known.reduce(0.0) { $0 + Double($1.receivedBytes) } / all) : 0
    }

    // MARK: FTP and SFTP files

    /// Downloads a file from an FTP or SFTP server (see `RemoteSession`), like any other download.
    @discardableResult
    func startRemote(_ source: URL, filename: String, size: Int64?, window: BrowserWindowModel?, fetch: @escaping DownloadItem.RemoteFetch) -> DownloadItem {
        let item = DownloadItem(remote: source, filename: DownloadNaming.safeFilename(filename), size: size,
                                privateWindow: window?.isPrivate == true ? window : nil, fetch: fetch)
        items.insert(item, at: 0)
        ExtensionServices.shared.downloadCreated(item)
        Task {
            guard let destination = await chooseDestination(for: item.filename, item: item, host: window?.window) else { return }
            item.setDestination(destination)
            runRemote(item)
        }
        return item
    }

    private func runRemote(_ item: DownloadItem) {
        guard let destination = item.destination, let fetch = item.remoteFetch else { item.state = .failed(Self.cannotRetry); return }
        let previous = item.remoteTask
        item.transferStarts()
        item.state = .downloading
        item.remoteTask = Task {
            // A paused transfer finishes writing before the next one starts.
            await previous?.value
            let size = (try? FileManager.default.attributesOfItem(atPath: destination.path)[.size] as? NSNumber)??.int64Value ?? 0
            do {
                try await fetch(destination, size) { received, expected in
                    Task { @MainActor in if item.state == .downloading { item.progressed(to: received, of: expected) } }
                }
                guard item.state == .downloading else { return }
                let final = (try? FileManager.default.attributesOfItem(atPath: destination.path)[.size] as? NSNumber)??.int64Value ?? 0
                item.receivedBytes = final
                item.expectedBytes = final
                item.state = .completed
            } catch {
                if item.state == .downloading { item.state = .failed(error.localizedDescription) }
            }
        }
    }

    func open(_ item: DownloadItem) {
        guard item.state == .completed, let url = item.destination else { return }
        // Gatekeeper checks apps and installers here, as when they are opened in Finder.
        NSWorkspace.shared.open(url)
    }

    func copyLink(_ item: DownloadItem) {
        guard let url = item.sourceURL else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(url.absoluteString, forType: .string)
    }

    func showInFinder(_ item: DownloadItem) {
        guard let url = item.destination else { return }
        NSWorkspace.shared.activateFileViewerSelecting([url])
    }

    /// Moves the finished file to the Trash and takes the download off the list.
    func deleteFile(of item: DownloadItem) {
        guard item.canDeleteFile, let url = item.destination else { return }
        do {
            try FileManager.default.trashItem(at: url, resultingItemURL: nil)
            forget { $0 === item }
        } catch {
            NSAlert(error: error).runModal()
        }
    }

    // MARK: WKDownloadDelegate

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse,
                  suggestedFilename: String) async -> URL? {
        guard let item = item(for: download) else {
            // Taken off the list before it began (a closed private window).
            return nil
        }
        if let part = item.part, let resume = item.resume {
            switch resume.answer(response, from: part.offset) {
            case .rest:
                item.canPause = true
                return part.file
            case .wholeFile:
                // The file changed, or this server sends it whole after all: what is here is replaced.
                setResume(DownloadResume(response, method: "GET"), for: item)
                item.canPause = item.resume != nil
                item.part = (partFile(for: item, at: 0), 0)
                return item.part?.file
            case .refused:
                item.part = nil
                discardUnfinished(item)
                item.state = .failed("The server didn't continue this download. Try again to start from the beginning.")
                return nil
            }
        }
        setResume(DownloadResume(response, method: download.originalRequest?.httpMethod), for: item)
        item.canPause = item.resume != nil
        let destination = await chooseDestination(for: suggestedFilename, item: item, host: download.webView?.window)
        if let destination { item.setDestination(destination) }
        return destination
    }

    private func chooseDestination(for suggestedFilename: String, item: DownloadItem, host: NSWindow?) async -> URL? {
        guard let folder = folder ?? FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first else {
            item.state = .failed("Downloads are unavailable.")
            return nil
        }
        // Settings › General › Ask where to save each file: a save panel (the sandbox allows the file the user picks).
        if ProfileStore.shared.settings.askWhereToSave {
            let panel = NSSavePanel()
            panel.directoryURL = folder
            panel.nameFieldStringValue = DownloadNaming.uniqueDestination(in: folder, for: suggestedFilename).lastPathComponent
            panel.canCreateDirectories = true
            let response = if let host { await panel.beginSheetModal(for: host) } else { panel.runModal() }
            guard response == .OK, let chosen = panel.url else {
                item.state = .cancelled
                return nil
            }
            // The panel already asked about replacing an existing file.
            try? FileManager.default.removeItem(at: chosen)
            return chosen
        }
        return DownloadNaming.uniqueDestination(in: folder, for: suggestedFilename)
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let item = item(for: download), item.state == .downloading else { return }
        item.download = nil
        Task {
            await joinPart(of: item)
            finish(item)
        }
    }

    /// The last piece is on disk. A file that isn't as long as the server said is never passed off as complete.
    private func finish(_ item: DownloadItem) {
        if let resume = item.resume, let size = item.destination.flatMap(DownloadResume.size), size != resume.total {
            discardUnfinished(item)
            item.state = .failed("The download was incomplete. Try again to start from the beginning.")
            return
        }
        if let total = item.resume?.total { item.receivedBytes = total; item.expectedBytes = total }
        setResume(nil, for: item)
        // No "Where from" for private downloads (Spotlight indexes it); macOS's quarantine stays on every file.
        if let file = item.destination, !item.isPrivate { Self.recordSource(file, source: item.sourceURL, page: item.pageURL) }
        item.state = .completed
    }

    /// Every file Saker creates is already quarantined by macOS (the App Sandbox marks it, with Saker as the agent), so
    /// Gatekeeper checks downloads when they are opened, as Windows adds the Mark of the Web. Saker leaves that mark
    /// alone and adds where the file came from (Finder's "Where from", com.apple.metadata:kMDItemWhereFroms), as Safari does.
    nonisolated static func recordSource(_ file: URL, source: URL?, page: URL?) {
        // Only web addresses are recorded (not blob: or data: addresses, which hold the file itself).
        let sources = [source, page].compactMap { $0 }
            .filter { ["http", "https"].contains($0.scheme?.lowercased() ?? "") && $0.user == nil && $0.password == nil }
            .map(\.absoluteString)
        guard !sources.isEmpty, let data = try? PropertyListSerialization.data(fromPropertyList: sources, format: .binary, options: 0) else { return }
        let result = data.withUnsafeBytes { bytes in
            setxattr(file.path, "com.apple.metadata:kMDItemWhereFroms", bytes.baseAddress, bytes.count, 0, 0)
        }
        if result != 0 { browserLog.error("Could not record where a download came from: \(errno, privacy: .public)") }
    }

    func download(_ download: WKDownload, didFailWithError error: any Error, resumeData: Data?) {
        guard let item = item(for: download), item.state == .downloading else { return }
        item.download = nil
        Task {
            await joinPart(of: item)
            if item.resume == nil { discardUnfinished(item) }
            item.state = .failed(error.localizedDescription)
        }
    }
}

// MARK: Context-menu downloads

extension BrowserTab {
    /// WebKit's private UI delegate method for "Download Linked File", "Download Image" and "Download Video" in the
    /// page's context menu (approved 2026-12-04), handled like any other download. WebKit calls it only if it has it;
    /// without it those items start nothing.
    @objc(_webView:contextMenuDidCreateDownload:)
    func webView(_ webView: WKWebView, contextMenuDidCreate download: WKDownload) {
        DownloadManager.shared.track(download, from: webView)
        statusMessage = "Downloading “\(download.originalRequest?.url?.lastPathComponent ?? "file")”. See Downloads in the toolbar."
    }
}
