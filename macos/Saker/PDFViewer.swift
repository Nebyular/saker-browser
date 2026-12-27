import AppKit
import Observation
import SwiftUI
import WebKit

/// The PDF on screen in a tab. WebKit shows the PDF itself, in its own sandboxed process; this adds what WebKit's view
/// lacks: going to a page, and pictures of the pages. Those come from Saker's PDF helper (see `PDFService`).
@MainActor @Observable
final class PDFTab {
    let url: URL
    private(set) var pageCount: Int?
    private(set) var problem: String?
    private(set) var isReading = false
    var showsPages = false { didSet { if showsPages { read() } } }
    /// The page last gone to from the bar or the pictures. WebKit doesn't say which page is on screen.
    private(set) var lastPage: Int?
    private(set) var pictures: [Int: NSImage] = [:]

    /// Where `go(to:)` last went. macOS 27.2's WebKit loads a PDF again to go to a page (27.3's doesn't); the tab uses this to
    /// tell that from a new page or a reload, and keeps this object.
    @ObservationIgnored var jumpedTo: URL?

    @ObservationIgnored private weak var tab: BrowserTab?
    @ObservationIgnored private var connection: NSXPCConnection?
    @ObservationIgnored private var copy: PDFCopy?
    @ObservationIgnored private var requested = Set<Int>()
    @ObservationIgnored private var reading: Task<Void, Never>?

    private static let world = WKContentWorld.world(name: "SakerPDF")

    init(url: URL, tab: BrowserTab) {
        self.url = url
        self.tab = tab
        // A file on this Mac is read at once. A website's PDF would be asked for a second time, so that waits until its
        // pages are wanted.
        if url.isFileURL { read() }
    }

    static func isPDF(_ webView: WKWebView) async -> Bool {
        (try? await webView.callAsyncJavaScript("return document.contentType", arguments: [:], in: nil, contentWorld: world)) as? String == "application/pdf"
    }

    func go(to page: Int) {
        guard page >= 1, pageCount.map({ page <= $0 }) ?? true else { return }
        lastPage = page
        var target = tab?.webView.url.flatMap { URLComponents(url: $0, resolvingAgainstBaseURL: false) }
        target?.fragment = "page=\(page)"
        jumpedTo = target?.url
        // Replacing the #page part moves WebKit's view without adding a step to Back.
        tab?.webView.callAsyncJavaScript("location.replace('#page=' + page)", arguments: ["page": page], in: nil, in: Self.world)
    }

    func read() {
        guard pageCount == nil, !isReading, let tab else { return }
        isReading = true
        problem = nil
        reading = Task {
            defer { isReading = false }
            do {
                let copy = try await PDFCopy(of: url, from: tab.webView)
                try Task.checkCancellation()
                self.copy = copy
                let handle = try FileHandle(forReadingFrom: copy.file)
                defer { try? handle.close() }
                let (count, reason) = await withCheckedContinuation { (continuation: CheckedContinuation<(Int, String?), Never>) in
                    let once = Once(continuation)
                    guard let service = service(onError: { once.resume((0, "This PDF's pages can't be read.")) }) else { return }
                    service.open(handle) { once.resume(($0, $1)) }
                }
                if count > 0 { pageCount = count } else { problem = reason ?? "This PDF's pages can't be read." }
            } catch {
                guard !Task.isCancelled else { return }
                browserLog.error("PDF copy: \((error as NSError).domain, privacy: .public) \((error as NSError).code)")
                problem = "This PDF's pages can't be read. The website may allow the file to be opened only once."
            }
        }
    }

    /// Asks for a page's picture when it scrolls into view.
    func needPicture(of page: Int) {
        guard requested.insert(page).inserted else { return }
        service(onError: {})?.picture(page: page, side: 300) { data, width, height in
            guard let data, width > 0, height > 0, width <= PDFHelper.sideLimit, height <= PDFHelper.sideLimit, data.count == width * height * 4,
                  let provider = CGDataProvider(data: data as CFData),
                  let image = CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: width * 4,
                                      space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue),
                                      provider: provider, decode: nil, shouldInterpolate: true, intent: .defaultIntent) else { return }
            Task { @MainActor [weak self] in self?.pictures[page] = NSImage(cgImage: image, size: NSSize(width: width / 2, height: height / 2)) }
        }
    }

    private func service(onError: @escaping @Sendable () -> Void) -> (any PDFService)? {
        if connection == nil {
            let made = NSXPCConnection(serviceName: PDFHelper.serviceName)
            made.remoteObjectInterface = NSXPCInterface(with: PDFService.self)
            made.resume()
            connection = made
        }
        return connection?.remoteObjectProxyWithErrorHandler { error in
            browserLog.error("PDF helper: \(error.localizedDescription, privacy: .public)")
            onError()
        } as? any PDFService
    }

    /// Saves to Downloads: the copy already read if there is one, or a download like any other.
    func save() {
        guard let tab else { return }
        if url.isFileURL || copy != nil {
            guard let source = copy?.file, let folder = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first else {
                tab.statusMessage = "This PDF is already on this Mac."
                return
            }
            if url.isFileURL { tab.statusMessage = "This PDF is already on this Mac."; return }
            let destination = DownloadNaming.uniqueDestination(in: folder, for: copy?.name ?? url.lastPathComponent)
            do {
                try FileManager.default.copyItem(at: source, to: destination)
                DownloadManager.shared.addSaved(destination, from: url.absoluteString, privateWindow: tab.window?.isPrivate == true ? tab.window : nil)
                tab.statusMessage = "Saved “\(destination.lastPathComponent)” to Downloads."
            } catch { tab.statusMessage = "The PDF could not be saved." }
            return
        }
        let webView = tab.webView
        webView.startDownload(using: URLRequest(url: url)) { DownloadManager.shared.track($0, from: webView) }
    }

    func close() {
        reading?.cancel()
        connection?.invalidate()
        connection = nil
        copy = nil
    }
}

/// Resumes a continuation once, from whichever of the answer and the error handler comes first.
final class Once<Value: Sendable>: @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: CheckedContinuation<Value, Never>?
    init(_ continuation: CheckedContinuation<Value, Never>) { self.continuation = continuation }
    /// False if it was resumed before.
    @discardableResult
    func resume(_ value: Value) -> Bool {
        lock.lock()
        let waiting = continuation
        continuation = nil
        lock.unlock()
        waiting?.resume(returning: value)
        return waiting != nil
    }
}

/// A temporary copy of a website's PDF, fetched by WebKit with the page's own sign-in and deleted with this object
/// (or as Saker quits). Cancelling the task that asked for it stops the transfer. A local file is used where it is.
@MainActor
final class PDFCopy: NSObject, WKDownloadDelegate {
    let file: URL
    private(set) var name: String?
    private let isTemporary: Bool
    private let sizeLimit: Int64
    private var finished: CheckedContinuation<Void, any Error>?
    private var transfer: WKDownload?
    private var progress: NSKeyValueObservation?
    private var isStopped = false

    init(of url: URL, from webView: WKWebView, sizeLimit: Int64 = Int64(PDFHelper.sizeLimit)) async throws {
        self.sizeLimit = sizeLimit
        isTemporary = !url.isFileURL
        file = url.isFileURL ? URL(fileURLWithPath: url.path) : PrivateTemporaryFiles.path("pdf-\(UUID().uuidString).pdf")
        super.init()
        guard isTemporary else { return }
        var request = URLRequest(url: url)
        request.cachePolicy = .returnCacheDataElseLoad
        try await withTaskCancellationHandler { try await fetch(request, from: webView) } onCancel: {
            Task { @MainActor in self.stop(CancellationError()) }
        }
    }

    private func fetch(_ request: URLRequest, from webView: WKWebView) async throws {
        try Task.checkCancellation()
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, any Error>) in
            finished = continuation
            webView.startDownload(using: request) { self.begin($0) }
        }
    }

    private func begin(_ download: WKDownload) {
        guard !isStopped else { return download.cancel { _ in } }
        download.delegate = self
        transfer = download
        // The length a server gives, if any, need not be true.
        progress = download.progress.observe(\.completedUnitCount) { [weak self, sizeLimit] progress, _ in
            guard progress.completedUnitCount > sizeLimit else { return }
            Task { @MainActor in self?.stop(CocoaError(.fileReadTooLarge)) }
        }
    }

    private func stop(_ error: any Error) {
        guard let finished else { return }
        isStopped = true
        transfer?.cancel { _ in }
        end()
        finished.resume(throwing: error)
    }

    private func end() {
        progress = nil
        transfer = nil
        finished = nil
    }

    deinit { if isTemporary { try? FileManager.default.removeItem(at: file) } }

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse, suggestedFilename: String) async -> URL? {
        guard response.expectedContentLength <= sizeLimit, response.mimeType != "text/html" else { return nil }
        name = suggestedFilename
        return file
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let finished else { return }
        // A quick answer can end before its progress was seen.
        guard (DownloadResume.size(of: file) ?? 0) <= sizeLimit else { return stop(CocoaError(.fileReadTooLarge)) }
        end()
        finished.resume()
    }
    func download(_ download: WKDownload, didFailWithError error: any Error, resumeData: Data?) {
        let waiting = finished
        end()
        waiting?.resume(throwing: error)
    }
}

/// The bar above a PDF: pages, go to page, zoom, find, print and save.
struct PDFBar: View {
    let pdf: PDFTab
    let tab: BrowserTab
    @State private var typed = ""

    var body: some View {
        HStack(spacing: 10) {
            Button("Pages", systemImage: "sidebar.left") { pdf.showsPages.toggle() }
                .help(pdf.showsPages ? "Hide pages" : "Show pages")
            Divider().frame(height: 16)
            Text("Go to page").font(.callout).foregroundStyle(.secondary)
            TextField("Page", text: $typed)
                .textFieldStyle(.roundedBorder)
                .frame(width: 52)
                .multilineTextAlignment(.trailing)
                .onSubmit { if let page = Int(typed.trimmingCharacters(in: .whitespaces)) { pdf.go(to: page) } }
            if let count = pdf.pageCount { Text("of \(count)").font(.callout).foregroundStyle(.secondary).monospacedDigit() }
            Spacer()
            Button("Zoom Out", systemImage: "minus.magnifyingglass") { tab.zoomOut() }.help("Zoom Out (⌘-)")
            Button("Zoom In", systemImage: "plus.magnifyingglass") { tab.zoomIn() }.help("Zoom In (⌘+)")
            Divider().frame(height: 16)
            Button("Find", systemImage: "text.magnifyingglass") { tab.showFind() }.help("Find in this PDF (⌘F)")
            Button("Print…", systemImage: "printer") { tab.print() }.help("Print (⌘P)")
            Button("Save to Downloads", systemImage: "square.and.arrow.down") { pdf.save() }.help("Save to Downloads")
        }
        .labelStyle(.iconOnly)
        .buttonStyle(.borderless)
        .padding(.horizontal, 12)
        .padding(.vertical, 6)
        .onChange(of: pdf.lastPage) { typed = pdf.lastPage.map(String.init) ?? "" }
        .accessibilityElement(children: .contain)
        .accessibilityLabel("PDF")
    }
}

/// Pictures of the PDF's pages; clicking one goes to it.
struct PDFPagesList: View {
    let pdf: PDFTab

    var body: some View {
        ScrollView {
            if let count = pdf.pageCount {
                LazyVStack(spacing: 12) {
                    ForEach(1...count, id: \.self) { page in
                        Button { pdf.go(to: page) } label: {
                            VStack(spacing: 4) {
                                Group {
                                    if let picture = pdf.pictures[page] { Image(nsImage: picture).resizable().scaledToFit() } else {
                                        Rectangle().fill(.quaternary).aspectRatio(0.75, contentMode: .fit)
                                    }
                                }
                                .frame(maxWidth: 130, maxHeight: 170)
                                .overlay(Rectangle().strokeBorder(page == pdf.lastPage ? Color.accentColor : .gray.opacity(0.4), lineWidth: page == pdf.lastPage ? 2 : 1))
                                Text("\(page)").font(.caption).foregroundStyle(.secondary)
                            }
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel("Page \(page)")
                        .onAppear { pdf.needPicture(of: page) }
                    }
                }
                .padding(12)
            } else if let problem = pdf.problem {
                Text(problem).font(.callout).foregroundStyle(.secondary).padding(12)
            } else {
                ProgressView().padding(20)
            }
        }
        .frame(width: 168)
    }
}
