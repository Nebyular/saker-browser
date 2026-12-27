import Foundation
import Testing
import WebKit
@testable import Saker

/// A download's file is known by what it is, not only by its name.
@MainActor struct DownloadFileTests {
    private func folder() throws -> URL {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-files-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    private func write(_ records: [DownloadRecord], in folder: URL, resumeFor ids: [UUID] = [], total: Int64 = 100) throws {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode(records).write(to: folder.appendingPathComponent("downloads.json"))
        let resume = folder.appendingPathComponent("download-resume", isDirectory: true)
        try FileManager.default.createDirectory(at: resume, withIntermediateDirectories: true)
        let response = HTTPURLResponse(url: URL(string: "https://example.com/f")!, statusCode: 200, httpVersion: nil,
                                       headerFields: ["Accept-Ranges": "bytes", "ETag": "\"a\"", "Content-Length": "\(total)"])!
        let data = try JSONEncoder().encode(#require(DownloadResume(response, method: "GET")))
        for id in ids { try data.write(to: resume.appendingPathComponent(id.uuidString + ".resume")) }
    }

    private func record(_ file: URL, _ state: DownloadRecord.State, received: Int64, identity: FileIdentity? = nil, started: Date = Date().addingTimeInterval(-60)) -> DownloadRecord {
        var record = DownloadRecord(id: UUID(), started: started, filename: file.lastPathComponent, path: file.path, state: state, received: received, expected: 100)
        record.identity = identity
        return record
    }

    @Test func aNameIsReservedOnce() throws {
        let folder = try folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let first = try DownloadFile.create(in: folder, for: "a.txt"), second = try DownloadFile.create(in: folder, for: "a.txt")
        #expect(first.url.lastPathComponent == "a.txt" && second.url.lastPathComponent == "a (1).txt")
        #expect(throws: (any Error).self) { try DownloadFile.create(at: first.url) }
        // Names promised to others, and links to nothing, are taken as well.
        #expect(DownloadNaming.uniqueDestination(in: folder, for: "B.txt", taken: [DownloadNaming.key(folder.appendingPathComponent("b.txt"))]).lastPathComponent == "B (1).txt")
        try FileManager.default.createSymbolicLink(at: folder.appendingPathComponent("c.txt"), withDestinationURL: folder.appendingPathComponent("none"))
        #expect(try DownloadFile.create(in: folder, for: "c.txt").url.lastPathComponent == "c (1).txt")
        #expect(!FileManager.default.fileExists(atPath: folder.appendingPathComponent("none").path))
    }

    @Test func onlyTheSameFileIsWrittenTo() throws {
        let folder = try folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = try DownloadFile.create(in: folder, for: "a.bin")
        var handle = try file.open(from: 0)
        try handle.write(contentsOf: Data("abcdef".utf8))
        try handle.close()
        handle = try file.open(from: 3)
        try handle.write(contentsOf: Data("X".utf8))
        try handle.close()
        #expect(try Data(contentsOf: file.url) == Data("abcX".utf8))
        #expect(file.size == 4)
        // Moved away, with another file or a link in its place.
        let moved = folder.appendingPathComponent("moved")
        try FileManager.default.moveItem(at: file.url, to: moved)
        #expect(throws: (any Error).self) { try file.open(from: 0) }
        try Data("mine".utf8).write(to: file.url)
        #expect(!file.isHere && refuses(file))
        #expect(try Data(contentsOf: file.url) == Data("mine".utf8))
        try FileManager.default.removeItem(at: file.url)
        try FileManager.default.createSymbolicLink(at: file.url, withDestinationURL: moved)
        #expect(!file.isHere && refuses(file))
        #expect(try Data(contentsOf: moved) == Data("abcX".utf8))
    }

    private func refuses(_ file: DownloadFile) -> Bool { (try? file.open(from: 0)) == nil }

    @Test func aReplacedFileIsNeverOpenedOrDeleted() throws {
        let folder = try folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appendingPathComponent("a.txt")
        try Data("abc".utf8).write(to: file)
        let manager = DownloadManager(directory: folder, folder: folder)
        let item = manager.addSaved(file, from: nil)
        #expect(item.openableFile == file && item.canDeleteFile && !item.isMissing)
        manager.save()
        try FileManager.default.moveItem(at: file, to: folder.appendingPathComponent("kept.txt"))
        #expect(item.isMissing && item.openableFile == nil)
        try Data("other".utf8).write(to: file)
        for item in [item, try #require(DownloadManager(directory: folder, folder: folder).items.first)] {
            #expect(item.isMissing && !item.canDeleteFile && item.openableFile == nil && item.file == nil)
            manager.deleteFile(of: item)
        }
        #expect(try Data(contentsOf: file) == Data("other".utf8))
    }

    @Test func forgettingAnUnfinishedDownloadLeavesOthersFiles() throws {
        let folder = try folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let mine = try DownloadFile.create(in: folder, for: "mine.bin"), replaced = try DownloadFile.create(in: folder, for: "replaced.bin")
        let records = [record(mine.url, .paused, received: 0, identity: mine.identity), record(replaced.url, .paused, received: 0, identity: replaced.identity)]
        try FileManager.default.moveItem(at: replaced.url, to: folder.appendingPathComponent("away"))
        try Data("other".utf8).write(to: replaced.url)
        try write(records, in: folder, resumeFor: records.map(\.id))
        let manager = DownloadManager(directory: folder, folder: folder)
        #expect(manager.items.count == 2)
        #expect(manager.items.last?.resumableBytes() == nil)
        manager.forget { _ in true }
        #expect(!FileManager.default.fileExists(atPath: mine.url.path))
        #expect(try Data(contentsOf: replaced.url) == Data("other".utf8))
    }

    /// Lists from 0.1.2 have no identities.
    @Test func earlierListsKeepWorking() throws {
        let folder = try folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        func file(_ name: String, _ text: String) throws -> URL {
            let url = folder.appendingPathComponent(name)
            try Data(text.utf8).write(to: url)
            return url
        }
        let done = try file("done", "abc"), paused = try file("paused", "abcd"), older = try file("older", "abcd"), another = try file("another", "zzzzz")
        let later = Date().addingTimeInterval(3600)
        let records = [record(done, .completed, received: 3), record(paused, .paused, received: 4),
                       // Made before its download started: not the download's.
                       record(older, .paused, received: 4, started: later),
                       record(another, .completed, received: 3, started: later)]
        try write(records, in: folder, resumeFor: records.map(\.id))
        let text = try String(contentsOf: folder.appendingPathComponent("downloads.json"), encoding: .utf8)
        #expect(!text.contains("identity"))
        let items = DownloadManager(directory: folder, folder: folder).items
        #expect(items.count == 4)
        #expect(items[0].openableFile == done && items[0].canDeleteFile)
        #expect(items[1].resumableBytes() == 4)
        #expect(items[2].resumableBytes() == nil && items[2].file == nil)
        #expect(!items[3].canDeleteFile && items[3].openableFile == nil)
    }

    @Test func everyKindOfFileIsQuarantined() async throws {
        let folder = try folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        func mark(_ url: URL) -> [String: Any]? {
            var url = url
            url.removeAllCachedResourceValues()
            return (try? url.resourceValues(forKeys: [.quarantinePropertiesKey]))?.quarantineProperties
        }
        // As FTP and SFTP make them, then as a resumed one is joined.
        let file = try DownloadFile.create(in: folder, for: "a.bin")
        #expect(mark(file.url) != nil && FileIdentity.isMadeBySaker(file.url))
        let part = folder.appendingPathComponent("part")
        try Data("abc".utf8).write(to: part)
        try await DownloadResume.join(part, at: 0, into: file)
        #expect(mark(file.url) != nil)
        #expect(removexattr(file.url.path, "com.apple.quarantine", 0) != 0 || mark(file.url) == nil)
        DownloadManager.quarantine(file)
        #expect(mark(file.url) != nil)
    }

    @Test func namesStaySafe() {
        let safe = DownloadNaming.safeFilename
        #expect(safe(". .hidden") == "hidden")
        #expect(safe(" ..  ..a.txt") == "a.txt")
        #expect(safe("a\u{2028}b\u{2029}c.txt") == "abc.txt")
        let long = safe(String(repeating: "x", count: 300) + ".command")
        #expect(long.hasSuffix(".command") && long.count == 200)
        // An extension that is too long to keep never uncovers another one.
        #expect(!safe(String(repeating: "x", count: 190) + ".app." + String(repeating: "y", count: 60)).contains("."))
        let heavy = safe("e" + String(repeating: "\u{301}", count: 4000) + ".txt")
        #expect(heavy.utf8.count <= 240 && heavy.hasSuffix(".txt"))
        #expect(safe(String(repeating: "日", count: 199) + ".pdf").utf8.count <= 240)
    }

    @Test func privateDownloadsLeaveNoGapsInTheNumbers() throws {
        let folder = try folder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = try DownloadFile.create(in: folder, for: "a")
        let window = BrowserWindowModel(isPrivate: true)
        let hidden = DownloadItem(savedFile: file.url, source: nil, privateWindow: window)
        #expect(hidden.extensionID > 1_000_000_000)
        #expect(DownloadItem(savedFile: file.url, source: nil, privateWindow: nil).extensionID < 1_000_000_000)
    }

    @Test func theRecordedPageIsTheOneThatAsked() {
        let shown = URL(string: "https://news.example/story")!
        func page(main: Bool, _ scheme: String, _ host: String, _ port: Int = 0) -> URL? {
            DownloadItem.page(shown: shown, isMainFrame: main, scheme: scheme, host: host, port: port)
        }
        #expect(page(main: true, "https", "news.example") == shown)
        #expect(page(main: false, "https", "ads.example")?.absoluteString == "https://ads.example/")
        #expect(page(main: false, "http", "ads.example", 8080)?.absoluteString == "http://ads.example:8080/")
        #expect(page(main: false, "", "") == nil)
    }

    @Test func unencryptedStepsAreNoticed() {
        let secure = URL(string: "https://a.example/f"), plain = URL(string: "http://a.example/f"), local = URL(string: "http://127.0.0.1:8000/f")
        #expect(!DownloadManager.isUnencrypted([secure, nil, local]))
        #expect(DownloadManager.isUnencrypted([secure, plain]))
        #expect(DownloadManager.dropsEncryption(from: secure, to: plain) && DownloadManager.dropsEncryption(from: local, to: plain))
        #expect(!DownloadManager.dropsEncryption(from: plain, to: secure) && !DownloadManager.dropsEncryption(from: plain, to: plain) && !DownloadManager.dropsEncryption(from: secure, to: local))
    }

    @Test func leftoversOfOtherSakersGo() throws {
        let root = try folder()
        defer { try? FileManager.default.removeItem(at: root) }
        func make(_ name: String, old: Bool = false) throws -> URL {
            let url = root.appendingPathComponent(name)
            try Data("x".utf8).write(to: url)
            if old { try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-200_000)], ofItemAtPath: url.path) }
            return url
        }
        // No process has this number.
        let gone = [try make("saker-private-99999999"), try make("pdf-\(UUID().uuidString).pdf", old: true), try make("\(UUID().uuidString).40.part", old: true)]
        let kept = [try make("saker-private-\(getpid())"), try make("pdf-\(UUID().uuidString).pdf"), try make("other.pdf", old: true)]
        PrivateTemporaryFiles.removeLeftovers(in: root)
        #expect(gone.allSatisfy { !FileManager.default.fileExists(atPath: $0.path) })
        #expect(kept.allSatisfy { FileManager.default.fileExists(atPath: $0.path) })
    }
}

/// Against the test server named by SAKER_DOWNLOAD_SERVER (`tools/download-checks/run.sh`).
@Suite(.enabled(if: ProcessInfo.processInfo.environment["SAKER_DOWNLOAD_SERVER"] != nil), .serialized)
@MainActor struct DownloadServerTests {
    private let server = ProcessInfo.processInfo.environment["SAKER_DOWNLOAD_SERVER"] ?? ""

    private func start(_ path: String, in manager: DownloadManager, from webView: WKWebView) async -> DownloadItem {
        await withCheckedContinuation { continuation in
            webView.startDownload(using: URLRequest(url: URL(string: server + path)!)) { continuation.resume(returning: manager.track($0, from: webView)) }
        }
    }

    private func wait(_ done: () -> Bool) async throws { for _ in 0..<800 where !done() { try await Task.sleep(for: .milliseconds(25)) } }

    @Test func filesAreKnownMarkedAndKeptApart() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-served-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let webView = WKWebView(), manager = DownloadManager(directory: folder, folder: folder)
        let first = await start("/redirect", in: manager, from: webView)
        try await wait { first.state != .downloading }
        #expect(first.state == .completed && first.file?.size == 6)
        #expect(first.finalURL?.path == "/final.txt")
        #expect(first.file.map { FileIdentity.isMadeBySaker($0.url) } == true)
        // An empty file is a file too.
        let empty = await start("/empty.txt", in: manager, from: webView)
        try await wait { empty.state != .downloading }
        #expect(empty.state == .completed && empty.file?.size == 0)
        // Two at once with one name.
        let a = await start("/slow", in: manager, from: webView), b = await start("/slow", in: manager, from: webView)
        try await wait { a.receivedBytes > 0 && b.receivedBytes > 0 }
        #expect(a.file != nil && b.file != nil && a.destination != b.destination)
        // One is paused, moved and replaced: going on makes a new file and leaves the user's alone.
        manager.pause(a)
        try await wait { a.state == .paused }
        let place = try #require(a.destination)
        try FileManager.default.moveItem(at: place, to: folder.appendingPathComponent("moved"))
        try Data("mine".utf8).write(to: place)
        manager.retry(a)
        try await wait { a.state == .downloading && a.receivedBytes > 0 && a.file != nil || a.state == .completed }
        #expect(a.destination != place)
        manager.cancel(a)
        manager.cancel(b)
        try await wait { a.state != .downloading && b.state != .downloading }
        #expect(try Data(contentsOf: place) == Data("mine".utf8))
    }

    @Test func httpsOnlyStopsARedirectToHTTP() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-served-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let before = ProfileStore.shared.settings.httpsOnly
        ProfileStore.shared.settings.httpsOnly = true
        defer { ProfileStore.shared.settings.httpsOnly = before; try? FileManager.default.removeItem(at: folder) }
        let webView = WKWebView(), manager = DownloadManager(directory: folder, folder: folder)
        let item = await start("/to-http", in: manager, from: webView)
        try await wait { item.state != .downloading }
        guard case .failed(let reason) = item.state else { Issue.record("Not stopped"); return }
        #expect(reason.contains("HTTPS-only") && item.file == nil)
    }

    @Test func anEndlessPDFIsStopped() async throws {
        let webView = WKWebView()
        await #expect(throws: CocoaError.self) { try await PDFCopy(of: URL(string: server + "/endless.pdf")!, from: webView, sizeLimit: 3_000_000) }
        let reading = Task { try await PDFCopy(of: URL(string: server + "/endless.pdf")!, from: webView) }
        try await Task.sleep(for: .milliseconds(500))
        reading.cancel()
        await #expect(throws: CancellationError.self) { try await reading.value }
    }
}
