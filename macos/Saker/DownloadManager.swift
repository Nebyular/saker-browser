import AppKit
import Observation
import WebKit

/// One download in this session's list.
@MainActor @Observable
final class DownloadItem: Identifiable {
    enum State: Equatable {
        case downloading
        case completed
        case cancelled
        case failed(String)
    }

    let id = UUID()
    /// The number extensions know this download by (downloads API), unique while Saker runs.
    let extensionID: Int
    @ObservationIgnored private static var nextExtensionID = 1
    let started = Date()
    let sourceURL: URL?
    private(set) var filename: String
    private(set) var destination: URL?
    fileprivate(set) var state = State.downloading {
        didSet { if state != oldValue { ExtensionServices.shared.downloadChanged(self, from: oldValue) } }
    }
    fileprivate(set) var receivedBytes: Int64 = 0
    fileprivate(set) var expectedBytes: Int64 = -1

    @ObservationIgnored fileprivate var download: WKDownload?
    @ObservationIgnored fileprivate var resumeData: Data?
    @ObservationIgnored fileprivate weak var webView: WKWebView?
    @ObservationIgnored fileprivate var progressObservation: NSKeyValueObservation?

    /// The page the download started from, for the quarantine record.
    let pageURL: URL?

    /// A download from a private window: listed only in that window and dropped when it closes, reported only to
    /// extensions allowed in private windows (as `incognito`), and given no "Where from".
    let isPrivate: Bool
    /// The private window the download came from; nil for other downloads, and once that window is gone.
    @ObservationIgnored private(set) weak var privateWindow: BrowserWindowModel?

    fileprivate init(download: WKDownload, webView: WKWebView?) {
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

    private static func takeExtensionID() -> Int {
        defer { nextExtensionID += 1 }
        return nextExtensionID
    }

    fileprivate func attach(_ download: WKDownload) {
        self.download = download
        state = .downloading
        progressObservation = download.progress.observe(\.completedUnitCount, options: [.initial, .new]) { [weak self] progress, _ in
            let received = progress.completedUnitCount, expected = progress.totalUnitCount
            Task { @MainActor in
                self?.receivedBytes = received
                self?.expectedBytes = expected
            }
        }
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

/// The downloads of this session, shared by all windows. Files go straight to the Downloads folder, as on Windows.
@MainActor @Observable
final class DownloadManager: NSObject, WKDownloadDelegate {
    static let shared = DownloadManager()

    private(set) var items: [DownloadItem] = []

    /// The downloads `window` lists (private downloads only in their own window).
    func items(in window: BrowserWindowModel?) -> [DownloadItem] { items.filter { $0.isListed(in: window) } }

    func activeCount(in window: BrowserWindowModel?) -> Int { items(in: window).filter { $0.state == .downloading }.count }

    /// A private window is closing: its downloads leave the list (their files stay; one still downloading finishes
    /// unlisted), along with any private download whose window is already gone.
    func privateWindowClosed(_ window: BrowserWindowModel) {
        items.removeAll { $0.isPrivate && ($0.privateWindow == nil || $0.privateWindow === window) }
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
    func addSaved(_ file: URL, from source: String?) -> DownloadItem {
        Self.recordSource(file, source: source.flatMap(URL.init(string:)), page: nil)
        let item = DownloadItem(savedFile: file, source: source.flatMap(URL.init(string:)))
        items.insert(item, at: 0)
        ExtensionServices.shared.downloadCreated(item)
        return item
    }

    /// Removes downloads from the list (their files stay), for extensions' downloads.erase and browsingData.
    func forget(where shouldForget: (DownloadItem) -> Bool) {
        items.removeAll { $0.state != .downloading && shouldForget($0) }
    }

    private func item(for download: WKDownload) -> DownloadItem? {
        items.first { $0.download === download }
    }

    // MARK: Actions

    func cancel(_ item: DownloadItem) {
        guard item.state == .downloading, let download = item.download else { return }
        Task {
            let data = await download.cancel()
            item.resumeData = data
            item.state = .cancelled
            if data == nil { item.removePartialFile() }
        }
    }

    /// Resumes from where the download stopped when possible, otherwise starts it again from its address.
    func retry(_ item: DownloadItem) {
        // A private download is retried only in its own web view, never in an ordinary window's.
        guard item.state != .downloading, item.state != .completed,
              let webView = item.webView ?? (item.isPrivate ? nil : BrowserWindowModel.forKeyWindow()?.selectedTab?.webView) else {
            item.state = .failed("The download could not be retried. Download this file again from its webpage.")
            return
        }
        Task {
            let download: WKDownload
            if let data = item.resumeData {
                item.resumeData = nil
                download = await webView.resumeDownload(fromResumeData: data)
            } else if let url = item.sourceURL {
                item.removePartialFile()
                download = await webView.startDownload(using: URLRequest(url: url))
            } else {
                item.state = .failed("The download could not be retried. Download this file again from its webpage.")
                return
            }
            download.delegate = self
            item.attach(download)
        }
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

    // MARK: WKDownloadDelegate

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse,
                  suggestedFilename: String) async -> URL? {
        guard let folder = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first else {
            item(for: download)?.state = .failed("Downloads are unavailable.")
            return nil
        }
        // Settings › General › Ask where to save each file: a save panel (the sandbox allows the file the user picks).
        if ProfileStore.shared.settings.askWhereToSave {
            let panel = NSSavePanel()
            panel.directoryURL = folder
            panel.nameFieldStringValue = DownloadNaming.uniqueDestination(in: folder, for: suggestedFilename).lastPathComponent
            panel.canCreateDirectories = true
            let host = download.webView?.window
            let response = if let host { await panel.beginSheetModal(for: host) } else { panel.runModal() }
            guard response == .OK, let chosen = panel.url else {
                item(for: download)?.state = .cancelled
                return nil
            }
            // The panel already asked about replacing an existing file.
            try? FileManager.default.removeItem(at: chosen)
            item(for: download)?.setDestination(chosen)
            return chosen
        }
        let destination = DownloadNaming.uniqueDestination(in: folder, for: suggestedFilename)
        item(for: download)?.setDestination(destination)
        return destination
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let item = item(for: download) else { return }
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
        item.resumeData = resumeData
        item.state = .failed(error.localizedDescription)
        if resumeData == nil { item.removePartialFile() }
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
