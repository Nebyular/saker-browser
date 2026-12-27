import AppKit
import CryptoKit
import Foundation
import Testing
import WebKit
@testable import Saker

struct ToolbarSettingsTests {
    @Test func buttonsAreOnUntilTurnedOff() throws {
        let old = try JSONDecoder().decode(BrowserSettings.self, from: Data("{}".utf8))
        #expect(old.showFavouritesButton && old.showDownloadsButton && old.showSyncButton)
        var changed = old
        changed.showFavouritesButton = false
        let again = try JSONDecoder().decode(BrowserSettings.self, from: JSONEncoder().encode(changed))
        #expect(!again.showFavouritesButton && again.showSyncButton)
    }

    @Test func syncButtonFollowsTheState() {
        func state(_ status: SyncManager.Status, error: Bool = false, attention: Bool = false, synced: Bool = true) -> SyncIndicator {
            SyncIndicator(status: status, hasError: error, needsAttention: attention, hasSynced: synced)
        }
        #expect(state(.off) == .off)
        #expect(state(.off, error: true) == .off)
        #expect(state(.choosingSpace) == .needsSetup)
        #expect(state(.confirmingFirstSync, error: true) == .failed)
        #expect(state(.syncing, error: true) == .syncing)
        #expect(state(.idle) == .synced)
        #expect(state(.idle, synced: false) == .needsSetup)
        #expect(state(.idle, error: true) == .failed)
        #expect(state(.idle, attention: true) == .failed)
        #expect(state(.signedOut) == .failed)
    }

    @Test func websiteDataKindsAreInPlainWords() {
        #expect(WebsiteDataKinds.summary([WKWebsiteDataTypeCookies, WKWebsiteDataTypeDiskCache, WKWebsiteDataTypeMemoryCache]) == "Cookies, Cache")
        #expect(WebsiteDataKinds.summary([WKWebsiteDataTypeIndexedDBDatabases, WKWebsiteDataTypeLocalStorage]) == "Saved data")
        #expect(WebsiteDataKinds.summary([]) == "Other data")
    }
}

struct SavedDownloadsTests {
    private func response(_ headers: [String: String], status: Int = 200) -> HTTPURLResponse {
        HTTPURLResponse(url: URL(string: "https://example.com/a")!, statusCode: status, httpVersion: nil, headerFields: headers)!
    }

    private static let good = ["Accept-Ranges": "bytes", "ETag": "\"a\"", "Content-Length": "100"]

    @Test func onlyContinuableDownloadsCanPause() throws {
        func resume(_ change: [String: String], method: String? = "GET", status: Int = 200) -> DownloadResume? {
            var headers = Self.good
            for (name, value) in change { headers[name] = value.isEmpty ? nil : value }
            return DownloadResume(response(headers, status: status), method: method)
        }
        #expect(resume([:])?.total == 100)
        #expect(resume(["ETag": "", "Last-Modified": "Thu, 24 Dec 2026 00:00:00 GMT"], method: nil)?.etag == nil)
        #expect(resume(["ETag": "W/\"a\""]) == nil)
        #expect(resume(["Accept-Ranges": ""]) == nil)
        #expect(resume(["Content-Encoding": "gzip"]) == nil)
        #expect(resume([:], method: "POST") == nil)
        #expect(resume([:], status: 206) == nil)
    }

    @Test func onlyExactlyTheRestIsJoined() throws {
        let resume = try #require(DownloadResume(response(Self.good), method: "GET"))
        let request = resume.request(from: 40)
        #expect(request.value(forHTTPHeaderField: "Range") == "bytes=40-" && request.value(forHTTPHeaderField: "If-Range") == "\"a\"")
        func answer(_ range: String, tag: String = "\"a\"", status: Int = 206) -> DownloadResume.Answer {
            resume.answer(response(["Content-Range": range, "ETag": tag], status: status), from: 40)
        }
        #expect(answer("bytes 40-99/100") == .rest)
        #expect(answer("bytes 41-99/100") == .refused)
        #expect(answer("bytes 40-98/100") == .refused)
        #expect(answer("bytes 40-99/101") == .refused)
        #expect(answer("bytes 40-99/100", tag: "\"b\"") == .refused)
        #expect(answer("", status: 200) == .wholeFile)
        #expect(answer("", status: 416) == .refused)
    }

    @Test func joiningTwiceGivesTheSameFile() async throws {
        let folder = FileManager.default.temporaryDirectory
        let file = folder.appendingPathComponent(UUID().uuidString), part = folder.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: file) }
        // An earlier attempt was cut off after "de".
        try Data("abcde".utf8).write(to: file)
        try Data("defgh".utf8).write(to: part)
        try await DownloadResume.join(part, at: 3, into: #require(DownloadFile(existing: file)))
        #expect(try Data(contentsOf: file) == Data("abcdefgh".utf8))
        #expect(!FileManager.default.fileExists(atPath: part.path))
        try Data("x".utf8).write(to: part)
        await #expect(throws: (any Error).self) { try await DownloadResume.join(part, at: 99, into: #require(DownloadFile(existing: file))) }
        try? FileManager.default.removeItem(at: part)
    }

    /// Pauses three times, restarting Saker's list once, against a test server (SAKER_SLOW_URL; its file's SHA-256 is SAKER_SLOW_SHA).
    @Test(.enabled(if: ProcessInfo.processInfo.environment["SAKER_SLOW_URL"] != nil)) @MainActor func aResumedFileIsWhole() async throws {
        let environment = ProcessInfo.processInfo.environment
        let url = try #require(environment["SAKER_SLOW_URL"].flatMap(URL.init(string:)))
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-downloads-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let webView = WKWebView()
        let manager = DownloadManager(directory: folder, folder: folder)
        func wait(_ done: () -> Bool) async throws { for _ in 0..<1200 where !done() { try await Task.sleep(for: .milliseconds(25)) } }
        let item = await withCheckedContinuation { continuation in
            webView.startDownload(using: URLRequest(url: url)) { continuation.resume(returning: manager.track($0, from: webView)) }
        }
        var last: Int64 = 0
        for _ in 0..<3 {
            try await wait { item.receivedBytes > last + 1_000_000 }
            manager.pause(item)
            try await wait { item.state == .paused }
            #expect(item.state == .paused && item.receivedBytes > last && item.expectedBytes == 41_943_040)
            last = item.receivedBytes
            // A list read from disk now would know the same place.
            manager.save()
            let again = DownloadManager(directory: folder, folder: folder)
            #expect(again.items.first?.state == .paused)
            #expect(again.items.first?.receivedBytes == item.destination.flatMap(DownloadResume.size))
            manager.retry(item)
        }
        try await wait { item.receivedBytes > last }
        #expect(item.canPause)
        try await wait { item.state != .downloading }
        #expect(item.state == .completed && item.receivedBytes == 41_943_040)
        let data = try Data(contentsOf: #require(item.destination))
        #expect(SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined() == environment["SAKER_SLOW_SHA"])
        #expect(try FileManager.default.contentsOfDirectory(atPath: folder.appendingPathComponent("download-resume").path).isEmpty)
    }

    @Test @MainActor func theListIsKeptWithoutPrivateDownloads() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-downloads-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appendingPathComponent("a.txt")
        try Data("abc".utf8).write(to: file)
        let manager = DownloadManager(directory: folder)
        manager.addSaved(file, from: "https://example.com/a.txt")
        manager.addSaved(file, from: "https://example.com/secret", privateWindow: BrowserWindowModel(isPrivate: true))
        manager.save()
        let text = try String(contentsOf: folder.appendingPathComponent("downloads.json"), encoding: .utf8)
        #expect(!text.contains("secret"))
        let again = DownloadManager(directory: folder)
        #expect(again.items.map(\.filename) == ["a.txt"])
        // Reading the list must not ask for the shared list, which is still being made at launch.
        #expect(again.items.allSatisfy { $0.manager === again })
        #expect(again.items.first?.state == .completed && again.items.first?.receivedBytes == 3)
    }

    @Test @MainActor func aFinishedFileCanBeDeletedOrOnlyTakenOffTheList() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-downloads-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let kept = folder.appendingPathComponent("saker-test-kept-\(UUID().uuidString).txt")
        let deleted = folder.appendingPathComponent("saker-test-deleted-\(UUID().uuidString).txt")
        defer { for file in [folder, kept, deleted] { try? FileManager.default.removeItem(at: file) } }
        for file in [kept, deleted] { try Data("abc".utf8).write(to: file) }
        let manager = DownloadManager(directory: folder)
        let first = manager.addSaved(kept, from: nil), second = manager.addSaved(deleted, from: nil)
        #expect(first.canDeleteFile && second.canDeleteFile)
        manager.forget { $0 === first }
        #expect(FileManager.default.fileExists(atPath: kept.path) && manager.items.count == 1)
        manager.deleteFile(of: second)
        #expect(!FileManager.default.fileExists(atPath: deleted.path) && manager.items.isEmpty && !second.canDeleteFile)
    }

    @Test @MainActor func unfinishedDownloadsComeBackAsWhatTheyAre() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-downloads-\(UUID().uuidString)", isDirectory: true)
        let resume = folder.appendingPathComponent("download-resume", isDirectory: true)
        try FileManager.default.createDirectory(at: resume, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        func record(_ state: DownloadRecord.State, days: Double = 0) -> DownloadRecord {
            DownloadRecord(id: UUID(), started: Date().addingTimeInterval(-days * 86_400), filename: "f", state: state, received: 1, expected: 2)
        }
        let paused = record(.paused), orphan = record(.paused), crashed = record(.downloading), old = record(.completed, days: 40)
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode([paused, orphan, crashed, old]).write(to: folder.appendingPathComponent("downloads.json"))
        let data = try JSONEncoder().encode(#require(DownloadResume(response(Self.good), method: "GET")))
        for id in [paused.id, crashed.id] { try data.write(to: resume.appendingPathComponent(id.uuidString + ".resume")) }
        try Data(count: 7).write(to: resume.appendingPathComponent(crashed.id.uuidString + ".40.part"))
        let stray = resume.appendingPathComponent(UUID().uuidString + ".40.part")
        try Data([1]).write(to: stray)
        let items = DownloadManager(directory: folder, keepDays: 30).items
        #expect(items.count == 3)
        #expect(items[0].state == .paused)
        // Without what is needed to resume, a download can't go on.
        #expect(items[1].state == .failed("Saker closed before this download finished."))
        #expect(items[2].state == .paused && items[2].receivedBytes == 47)
        #expect(!FileManager.default.fileExists(atPath: stray.path))
    }
}

struct SiteIconTests {
    @Test func iconsAreKeptByHost() {
        #expect(SiteIcons.key(for: URL(string: "https://Example.com/a?b")) == "example.com")
        #expect(SiteIcons.key(for: URL(string: "http://nas.local:8080/")) == "nas.local:8080")
        #expect(SiteIcons.key(for: URL(string: "about:blank")) == nil)
        #expect(SiteIcons.key(for: URL(string: "file:///a")) == nil)
    }

    @Test @MainActor func decodesAndRejects() async throws {
        // More time than in the app: the whole suite runs at once.
        let decoder = SiteIconDecoder(timeLimit: .seconds(60))
        let svg = Data(#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="10" height="10" fill="lime"/></svg>"#.utf8)
        let pixels = try #require(await decoder.pixels(of: svg, type: ""))
        #expect(Array(pixels.prefix(4)) == [0, 255, 0, 255])
        #expect(SiteIcons.image(fromPixels: pixels) != nil)
        #expect(await decoder.pixels(of: Data("<html>not an icon".utf8), type: "text/html") == nil)
        #expect(await decoder.pixels(of: Data(#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1 1"></svg>"#.utf8), type: "") == nil)
        #expect(SiteIcons.image(fromPixels: Data([1, 2, 3])) == nil)
    }

    @Test @MainActor func clearedSitesLoseTheirIcons() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-icons-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let icons = SiteIcons(directory: folder)
        try Data([1]).write(to: folder.appendingPathComponent("0000.rgba"))
        icons.prune(keeping: ["example.com"])
        #expect(try FileManager.default.contentsOfDirectory(atPath: folder.path).isEmpty)
    }
}

struct PDFHelperTests {
    @Test @MainActor func helperCountsAndDrawsPages() async throws {
        let data = NSMutableData()
        var box = CGRect(x: 0, y: 0, width: 200, height: 400)
        let context = try #require(CGContext(consumer: CGDataConsumer(data: data)!, mediaBox: &box, nil))
        for _ in 0..<3 { context.beginPDFPage(nil); context.setFillColor(.black); context.fill(CGRect(x: 0, y: 200, width: 200, height: 200)); context.endPDFPage() }
        context.closePDF()
        func open(_ bytes: Data) async throws -> (Int, NSXPCConnection) {
            let file = FileManager.default.temporaryDirectory.appendingPathComponent("saker-\(UUID().uuidString).pdf")
            try bytes.write(to: file)
            defer { try? FileManager.default.removeItem(at: file) }
            let connection = NSXPCConnection(serviceName: PDFHelper.serviceName)
            connection.remoteObjectInterface = NSXPCInterface(with: PDFService.self)
            connection.resume()
            let handle = try FileHandle(forReadingFrom: file)
            let count = await withCheckedContinuation { continuation in
                let service = connection.remoteObjectProxyWithErrorHandler { @Sendable _ in continuation.resume(returning: -1) } as! any PDFService
                service.open(handle) { count, _ in continuation.resume(returning: count) }
            }
            return (count, connection)
        }
        let (count, connection) = try await open(data as Data)
        defer { connection.invalidate() }
        try #require(count == 3)
        let service = connection.remoteObjectProxyWithErrorHandler { @Sendable _ in } as! any PDFService
        let picture: (Data?, Int, Int) = await withCheckedContinuation { c in service.picture(page: 2, side: 300) { c.resume(returning: ($0, $1, $2)) } }
        #expect(picture.1 == 150 && picture.2 == 300)
        let pixels = try #require(picture.0)
        // The top half is black and the bottom half white.
        #expect(pixels[(30 * 150 + 75) * 4] < 20 && pixels[(270 * 150 + 75) * 4] > 235)
        let missing: Data? = await withCheckedContinuation { c in service.picture(page: 9, side: 300) { data, _, _ in c.resume(returning: data) } }
        #expect(missing == nil)
        let (bad, other) = try await open(Data("not a PDF".utf8))
        other.invalidate()
        #expect(bad == 0)
    }

    /// With SAKER_PDF_URL, the address of a PDF on a test server.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["SAKER_PDF_URL"] != nil)) @MainActor func copiesAWebsitesPDF() async throws {
        let url = try #require(ProcessInfo.processInfo.environment["SAKER_PDF_URL"].flatMap(URL.init(string:)))
        let webView = WKWebView()
        webView.load(URLRequest(url: url))
        for _ in 0..<200 where webView.isLoading || webView.url == nil { try await Task.sleep(for: .milliseconds(50)) }
        #expect(await PDFTab.isPDF(webView))
        var copy: PDFCopy? = try await PDFCopy(of: url, from: webView)
        let file = try #require(copy?.file)
        #expect(try Data(contentsOf: file).starts(with: Data("%PDF".utf8)))
        copy = nil
        #expect(!FileManager.default.fileExists(atPath: file.path))
    }
}
